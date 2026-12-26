//! Virtual specular motion-vector reprojection state and math for DLSS Ray Reconstruction.
//!
//! Tracks the previous frame's LH camera (`world_to_view_lh`, `view_to_clip_lh`) and computes
//! `curr_view_to_prev_clip = inv(curr_world_to_view_lh) * prev_world_to_view_lh * prev_view_to_clip_lh`
//! so `rrdecode` (`u4`) can reproject virtual reflected hit points (`d_surf + hit`) into the
//! previous frame's screen space and blend specular motion vectors on smooth reflective surfaces.

use std::sync::{Mutex, OnceLock, PoisonError};

/// Maximum frame gap before previous camera history is discarded.
const MAX_FRAME_GAP: u64 = 4;

#[derive(Clone, Copy)]
struct PrevCamera {
    world_to_view_lh: [[f32; 4]; 4],
    view_to_clip_lh: [[f32; 4]; 4],
    size: [u32; 2],
    frame: u64,
}

static PREV: Mutex<Option<PrevCamera>> = Mutex::new(None);

/// Parses the `LARP_RR_SPECULAR_MV` override value (enabled by default; opt out via `0|off|false`).
pub(crate) fn enabled_from_env(raw: Option<&str>) -> bool {
    !matches!(
        raw.map(|s| s.trim().to_ascii_lowercase()).as_deref(),
        Some("0" | "off" | "false")
    )
}

/// Returns whether specular motion vector synthesis (`u4`) is enabled.
/// Enabled by default; opt out via `LARP_RR_SPECULAR_MV=0|off|false`.
pub(crate) fn enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| enabled_from_env(std::env::var("LARP_RR_SPECULAR_MV").ok().as_deref()))
}

/// Clears retained previous-frame camera state (on RR disable, resize, or context destroy).
pub(crate) fn clear() {
    *PREV.lock().unwrap_or_else(PoisonError::into_inner) = None;
}

/// Row-vector 4x4 matrix multiply (`a * b`).
pub(crate) fn mul_mat4(a: [[f32; 4]; 4], b: [[f32; 4]; 4]) -> [[f32; 4]; 4] {
    std::array::from_fn(|r| {
        std::array::from_fn(|c| {
            let mut sum = 0.0f64;
            for k in 0..4 {
                sum += f64::from(a[r][k]) * f64::from(b[k][c]);
            }
            sum as f32
        })
    })
}

/// Inverts a rigid orthonormal LH row-vector view matrix (`world_to_view_lh` -> `view_to_world_lh`).
///
/// Upper-left 3x3 is transposed (`R^T`), and row 3 translation becomes `-t * R^T`.
pub(crate) fn invert_rigid_view(world_to_view_lh: [[f32; 4]; 4]) -> Option<[[f32; 4]; 4]> {
    if !world_to_view_lh.iter().flatten().all(|v| v.is_finite()) {
        return None;
    }
    let mut inv = [[0.0f32; 4]; 4];
    for r in 0..3 {
        for c in 0..3 {
            inv[r][c] = world_to_view_lh[c][r];
        }
    }
    let t = [world_to_view_lh[3][0], world_to_view_lh[3][1], world_to_view_lh[3][2]];
    for c in 0..3 {
        let mut dot = 0.0f64;
        for k in 0..3 {
            dot += f64::from(t[k]) * f64::from(inv[k][c]);
        }
        inv[3][c] = (-dot) as f32;
    }
    inv[3][3] = 1.0;
    inv.iter().flatten().all(|v| v.is_finite()).then_some(inv)
}

/// Computes `curr_view_to_prev_clip = inv(curr_wtv) * prev_wtv * prev_vtc`.
pub(crate) fn curr_view_to_prev_clip(
    curr_wtv: [[f32; 4]; 4],
    prev_wtv: [[f32; 4]; 4],
    prev_vtc: [[f32; 4]; 4],
) -> Option<[[f32; 4]; 4]> {
    let curr_vtw = invert_rigid_view(curr_wtv)?;
    let curr_view_to_prev_view = mul_mat4(curr_vtw, prev_wtv);
    let mat = mul_mat4(curr_view_to_prev_view, prev_vtc);
    mat.iter().flatten().all(|v| v.is_finite()).then_some(mat)
}

/// Advances previous-frame camera state and returns `curr_view_to_prev_clip` when valid history exists.
///
/// `camera_reset` should reflect only an actual engine camera cut/discontinuity (`of.reset`), not an
/// NGX feature creation/recreation (`!fits`), so specular motion vectors activate immediately whenever
/// a prior frame's camera of the same render resolution is already available.
pub(crate) fn advance(
    curr_wtv: [[f32; 4]; 4],
    curr_vtc: [[f32; 4]; 4],
    size: [u32; 2],
    frame: u64,
    camera_reset: bool,
) -> Option<[[f32; 4]; 4]> {
    if !enabled() {
        clear();
        return None;
    }
    let mut guard = PREV.lock().unwrap_or_else(PoisonError::into_inner);
    let result = if !camera_reset
        && let Some(prev) = *guard
        && prev.size == size
        && frame > prev.frame
        && frame - prev.frame <= MAX_FRAME_GAP
    {
        curr_view_to_prev_clip(curr_wtv, prev.world_to_view_lh, prev.view_to_clip_lh)
    } else {
        None
    };
    *guard = Some(PrevCamera {
        world_to_view_lh: curr_wtv,
        view_to_clip_lh: curr_vtc,
        size,
        frame,
    });
    result
}

/// Reference CPU model matching `rrdecode` `u4` virtual specular motion-vector synthesis.
#[cfg(test)]
pub(crate) fn reproject_virtual_mv_cpu(
    pixel: [u32; 2],
    size: [u32; 2],
    proj_scale: [f32; 2],
    mv_scale: [f32; 2],
    linear_depth: f32,
    hit_distance: f32,
    rough: f32,
    spec_luma: f32,
    diff_luma: f32,
    surf_mv: [f32; 2],
    curr_view_to_prev_clip: [[f32; 4]; 4],
) -> [f32; 2] {
    if linear_depth <= 0.0 || hit_distance <= 0.05 || rough >= 0.35 {
        return surf_mv;
    }
    let w = size[0] as f32;
    let h = size[1] as f32;
    let curr_uv = [(pixel[0] as f32 + 0.5) / w, (pixel[1] as f32 + 0.5) / h];
    let ndc = [curr_uv[0] * 2.0 - 1.0, (1.0 - curr_uv[1] * 2.0)];
    let p_view = [ndc[0] / proj_scale[0] * linear_depth, ndc[1] / proj_scale[1] * linear_depth, linear_depth];
    let d_surf = (p_view[0] * p_view[0] + p_view[1] * p_view[1] + p_view[2] * p_view[2]).sqrt();
    let ratio = (d_surf + hit_distance) / d_surf.max(1e-4);
    let p_virt = [p_view[0] * ratio, p_view[1] * ratio, p_view[2] * ratio];
    let prev_clip: [f32; 4] = std::array::from_fn(|c| {
        p_virt[0] * curr_view_to_prev_clip[0][c]
            + p_virt[1] * curr_view_to_prev_clip[1][c]
            + p_virt[2] * curr_view_to_prev_clip[2][c]
            + curr_view_to_prev_clip[3][c]
    });
    if !(prev_clip[3].is_finite() && prev_clip[3] > 1e-4) {
        return surf_mv;
    }
    let prev_ndc = [prev_clip[0] / prev_clip[3], prev_clip[1] / prev_clip[3]];
    let prev_uv = [prev_ndc[0] * 0.5 + 0.5, 0.5 - prev_ndc[1] * 0.5];
    let spec_mv = [
        ((prev_uv[0] - curr_uv[0]) * w) / mv_scale[0],
        ((prev_uv[1] - curr_uv[1]) * h) / mv_scale[1],
    ];
    if !spec_mv.iter().all(|v| v.is_finite()) {
        return surf_mv;
    }
    let dx = spec_mv[0] - surf_mv[0];
    let dy = spec_mv[1] - surf_mv[1];
    if (dx * dx + dy * dy).sqrt() > w.max(h) * 0.5 {
        return surf_mv;
    }
    let smooth_w = ((0.35 - rough) / 0.25).clamp(0.0, 1.0);
    let energy_w = (spec_luma / (spec_luma + diff_luma * 0.5).max(1e-4)).clamp(0.0, 1.0);
    let w_spec = smooth_w * energy_w;
    [
        surf_mv[0] + (spec_mv[0] - surf_mv[0]) * w_spec,
        surf_mv[1] + (spec_mv[1] - surf_mv[1]) * w_spec,
    ]
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::dlss::rrhit::{GpuCamera, view_to_clip_lh};

    fn identity_rot() -> [[f32; 4]; 4] {
        [
            [1.0, 0.0, 0.0, 0.0],
            [0.0, 1.0, 0.0, 0.0],
            [0.0, 0.0, 1.0, 0.0],
            [0.0, 0.0, 0.0, 1.0],
        ]
    }

    #[test]
    fn rigid_view_inversion_recovers_identity() {
        let cam = GpuCamera::from_rh_pose(identity_rot(), [12.5, -3.25, 48.0], [1.5, 2.5]).unwrap();
        let inv = invert_rigid_view(cam.world_to_view_lh).expect("rigid inverse");
        let prod = mul_mat4(cam.world_to_view_lh, inv);
        for r in 0..4 {
            for c in 0..4 {
                let want = if r == c { 1.0 } else { 0.0 };
                assert!((prod[r][c] - want).abs() < 1e-4, "prod[{r}][{c}] = {}", prod[r][c]);
            }
        }
    }

    #[test]
    fn stationary_camera_yields_zero_virtual_mv() {
        let cam = GpuCamera::from_rh_pose(identity_rot(), [0.0, 1.7, 0.0], [1.6, 2.8]).unwrap();
        let (vtc, proj) = view_to_clip_lh(cam.scale, [1712, 960], [0.15, 10_000.0], 1.0, true);
        let mat = curr_view_to_prev_clip(cam.world_to_view_lh, cam.world_to_view_lh, vtc).unwrap();
        let mv = reproject_virtual_mv_cpu(
            [856, 480],
            [1712, 960],
            proj,
            [1.0, 1.0],
            5.0,
            15.0,
            0.04,
            0.8,
            0.1,
            [0.0, 0.0],
            mat,
        );
        assert!(mv[0].abs() < 1e-3 && mv[1].abs() < 1e-3, "expected zero MV, got {mv:?}");
    }

    #[test]
    fn camera_pan_produces_smaller_parallax_for_distant_reflection_than_surface() {
        let prev_cam = GpuCamera::from_rh_pose(identity_rot(), [0.0, 0.0, 0.0], [1.6, 2.8]).unwrap();
        let curr_cam = GpuCamera::from_rh_pose(identity_rot(), [0.5, 0.0, 0.0], [1.6, 2.8]).unwrap();
        let (vtc, proj) = view_to_clip_lh(curr_cam.scale, [1712, 960], [0.15, 10_000.0], 1.0, true);
        let mat = curr_view_to_prev_clip(curr_cam.world_to_view_lh, prev_cam.world_to_view_lh, vtc).unwrap();

        // Surface at z=5m vs virtual reflection at z=5m + 20m = 25m.
        let near_mv = reproject_virtual_mv_cpu(
            [856, 480],
            [1712, 960],
            proj,
            [1.0, 1.0],
            5.0,
            0.1,
            0.02,
            1.0,
            0.0,
            [0.0, 0.0],
            mat,
        );
        let far_mv = reproject_virtual_mv_cpu(
            [856, 480],
            [1712, 960],
            proj,
            [1.0, 1.0],
            5.0,
            20.0,
            0.02,
            1.0,
            0.0,
            [0.0, 0.0],
            mat,
        );
        assert!(near_mv[0].abs() > far_mv[0].abs() * 3.0, "expected distant virtual reflection to move less than near surface: near={near_mv:?} far={far_mv:?}");

        // Matte surface (rough >= 0.35) preserves primary surface MV untouched.
        let matte_mv = reproject_virtual_mv_cpu(
            [856, 480],
            [1712, 960],
            proj,
            [1.0, 1.0],
            5.0,
            20.0,
            0.50,
            1.0,
            0.0,
            [4.2, -1.5],
            mat,
        );
        assert_eq!(matte_mv, [4.2, -1.5]);
    }

    static TEST_LOCK: Mutex<()> = Mutex::new(());

    #[test]
    fn advance_respects_reset_resize_and_frame_order() {
        let _lock = TEST_LOCK.lock().unwrap_or_else(PoisonError::into_inner);
        clear();
        let cam = GpuCamera::from_rh_pose(identity_rot(), [0.0, 0.0, 0.0], [1.6, 2.8]).unwrap();
        let (vtc, _) = view_to_clip_lh(cam.scale, [1712, 960], [0.15, 10_000.0], 1.0, true);
        // First frame has no history.
        assert!(advance(cam.world_to_view_lh, vtc, [1712, 960], 10, false).is_none());
        // Next frame produces valid reprojection matrix.
        assert!(advance(cam.world_to_view_lh, vtc, [1712, 960], 11, false).is_some());
        // Reset suppresses reprojection for that frame.
        assert!(advance(cam.world_to_view_lh, vtc, [1712, 960], 12, true).is_none());
        // Frame after reset recovers.
        assert!(advance(cam.world_to_view_lh, vtc, [1712, 960], 13, false).is_some());
        // Resize invalidates previous frame.
        assert!(advance(cam.world_to_view_lh, vtc, [1920, 1080], 14, false).is_none());
        // Large frame gap invalidates previous frame.
        assert!(advance(cam.world_to_view_lh, vtc, [1920, 1080], 25, false).is_none());
        clear();
    }

    #[test]
    fn pre_rr_seed_enables_specular_mv_on_first_rr_creation_frame() {
        let _lock = TEST_LOCK.lock().unwrap_or_else(PoisonError::into_inner);
        clear();
        let cam_prev = GpuCamera::from_rh_pose(identity_rot(), [0.0, 0.0, 0.0], [1.6, 2.8]).unwrap();
        let cam_curr = GpuCamera::from_rh_pose(identity_rot(), [0.25, 0.0, 0.0], [1.6, 2.8]).unwrap();
        let (vtc_prev, _) = view_to_clip_lh(cam_prev.scale, [1712, 960], [0.15, 10_000.0], 1.0, true);
        let (vtc_curr, _) = view_to_clip_lh(cam_curr.scale, [1712, 960], [0.15, 10_000.0], 1.0, true);

        // Frame 100: pre-RR SR frame while `rrdecode` compiles seeds camera history.
        assert!(advance(cam_prev.world_to_view_lh, vtc_prev, [1712, 960], 100, false).is_none());
        // Frame 101: first RR creation frame (`!fits` sets NGX reset=true, but engine `of.reset=false`).
        // Passing `of.reset` (false) instead of NGX reset activates specular MV immediately on frame 1 of RR.
        assert!(
            advance(cam_curr.world_to_view_lh, vtc_curr, [1712, 960], 101, false).is_some(),
            "first RR creation frame should activate specular MV when pre-RR camera history was seeded"
        );
        // Frame 102: RR feature recreation (e.g. preset change without camera cut) keeps specular MV active.
        assert!(advance(cam_curr.world_to_view_lh, vtc_curr, [1712, 960], 102, false).is_some());
        // Frame 103: actual engine camera cut (`of.reset=true`) suppresses specular MV for that single frame.
        assert!(advance(cam_curr.world_to_view_lh, vtc_curr, [1712, 960], 103, true).is_none());
        // Frame 104: recovers immediately after camera cut.
        assert!(advance(cam_curr.world_to_view_lh, vtc_curr, [1712, 960], 104, false).is_some());
        clear();
    }

    #[test]
    fn enabled_from_env_defaults_on_and_supports_opt_out() {
        assert!(enabled_from_env(None));
        assert!(enabled_from_env(Some("")));
        assert!(enabled_from_env(Some("1")));
        assert!(enabled_from_env(Some("true")));
        assert!(!enabled_from_env(Some("0")));
        assert!(!enabled_from_env(Some("off")));
        assert!(!enabled_from_env(Some("FALSE")));
        assert!(!enabled_from_env(Some(" 0 ")));
    }
}
