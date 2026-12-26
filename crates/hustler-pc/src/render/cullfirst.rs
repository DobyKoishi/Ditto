//! The title's culling on the card never runs without its pipelines
//! (`LARP_CULL_FIRST`, on by default; `=0`/`off`/`false`/`no` disables).
//!
//! Each frame the title builds a depth pyramid (`CS_InitDepthPyramid3x3`,
//! `CS_DepthPyramid2`/`4`, `PS_DownsampleMinDepth`), resets its counts
//! (`CS_InitBatchCullDispatchArgs`, `CS_BatchCullInitArgs`,
//! `CS_InitTotalCulledMeshlets`, `CS_ClearCulledMeshletOffsets`,
//! `CS_AllocBatchCSCullOutput`) and culls (`CS_BatchCullMeshlets` and its
//! forms, `CS_Prop_`/`Tree_`/`Grass_`/`Slod_`/`Simple_BatchCull`,
//! `CS_Visibility`, `CS_CullMaskPass`) into the counts its indirect mesh
//! dispatches read. One of them dropped leaves those draws with another
//! frame's counts: trees and objects flicker in and out. So a pipeline with
//! one of these programs is always waited for, prioritized, and treated as
//! lasting (never evicted or skipped).

use std::sync::OnceLock;

use super::desc::Stage;

/// The program name a shader container carries (`group:Name_hash`, ending
/// in `_Wrapped` in the container).
pub(crate) fn program_name(container: &[u8]) -> Option<&str> {
    const END: &[u8] = b"_Wrapped";
    let at = container.windows(END.len()).position(|w| w == END)?;
    let start = container[..at]
        .iter()
        .rposition(|&b| !(b.is_ascii_alphanumeric() || b == b'_' || b == b':'))
        .map_or(0, |i| i + 1);
    (at - start >= 4)
        .then(|| std::str::from_utf8(&container[start..at]).ok())
        .flatten()
}

/// A program name without its group (`group:`) and its hash suffix (`_445ed429`).
fn bare(name: &str) -> &str {
    let name = name.rsplit(':').next().unwrap_or(name);
    match name.rsplit_once('_') {
        Some((head, tail)) if tail.len() == 8 && tail.bytes().all(|b| b.is_ascii_hexdigit()) => head,
        _ => name,
    }
}

/// Whether the program named `name` builds the depth pyramid, resets the
/// culling's counts or culls.
pub(crate) fn in_chain(name: &str) -> bool {
    let n = bare(name);
    let has = |s: &str| n.contains(s);
    has("DepthPyramid")
        || has("DownsampleMinDepth")
        || has("HiZ")
        || has("Hiz")
        || has("BatchCull")
        || has("CullMeshlets")
        || has("CulledMeshlet")
        || has("BatchCSCull")
        || has("BatchNoCull")
        || has("CullMaskPass")
        || n == "CS_Visibility"
        || n == "CS_DistanceWindowEmissivesCulling"
}

/// Whether a `stage` shader with `container` is part of the culling chain
/// (compute and pixel programs only).
pub(crate) fn of_container(stage: &str, container: &[u8]) -> bool {
    matches!(stage, "compute" | "pixel") && program_name(container).is_some_and(in_chain)
}

/// Stage-typed convenience wrapper over [`of_container`].
pub(crate) fn of_stage(stage: Stage, container: &[u8]) -> bool {
    match stage {
        Stage::Compute => of_container("compute", container),
        Stage::Pixel | Stage::Quad => of_container("pixel", container),
        Stage::Vertex | Stage::Mesh => false,
    }
}

/// Protect the matching window draws from asynchronous pipeline skips too.
/// The detailed programs share names with unrelated surface materials.
/// Only these exact Series X programs participate in the handoff.
#[cfg(test)]
pub(crate) fn window_draw(hash: &str) -> bool {
    matches!(
        hash,
        "81749e9de9a48b7b"
            | "5661fc67ffeefd94"
            | "2deec721a63fe8a5"
            | "7bdefdfde461f6e3"
            | "ee41ebc3eb3fbbdc"
    )
}

/// Numeric-hash equivalent of `window_draw`.
pub(crate) fn window_draw_u64(hash: u64) -> bool {
    matches!(
        hash,
        0x8174_9e9d_e9a4_8b7b
            | 0x5661_fc67_ffee_fd94
            | 0x2dee_c721_a63f_e8a5
            | 0x7bde_fdfd_e461_f6e3
            | 0xee41_ebc3_eb3f_bbdc
    )
}

/// Whether a program draws the title's shadows, by its name (`CS_`/`MS_`/`VS_`/`PS_` programs of
/// cascaded, cached, local and tiled shadows): its pipeline is waited for, never skipped while it is made
/// ([`shadow_wait`]).
pub(crate) fn shadow_container(container: &[u8]) -> bool {
    program_name(container).is_some_and(|n| n.contains("Shadow"))
}

/// Parses an env flag that defaults to `true` unless set to `0`/`off`/`false`/`no`.
pub(crate) fn flag_enabled(value: Option<&str>) -> bool {
    !value.is_some_and(|v| {
        matches!(
            v.trim().to_ascii_lowercase().as_str(),
            "0" | "off" | "false" | "no"
        )
    })
}

/// `LARP_SHADOW_WAIT` (on by default; `0`/`off`/`false`/`no` disables): a draw of the title's shadows whose
/// pipeline is still being made waits for it instead of being skipped.
/// Cached far cascades keep a skipped caster missing until redrawn, causing shadow flicker.
pub(crate) fn shadow_wait() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = flag_enabled(std::env::var("LARP_SHADOW_WAIT").ok().as_deref());
        tracing::info!(
            on,
            "pipelines: shadow draws wait for their pipeline, never skipped while it is made (LARP_SHADOW_WAIT)"
        );
        on
    })
}

/// `LARP_CULL_FIRST` (on by default; `0`/`off`/`false`/`no` disables).
pub(crate) fn on() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = flag_enabled(std::env::var("LARP_CULL_FIRST").ok().as_deref());
        tracing::info!(
            on,
            "culling: the title's culling chain waits for its pipelines and is never skipped (LARP_CULL_FIRST)"
        );
        on
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_are_read_from_the_container() {
        assert_eq!(
            program_name(b"\0\x01billboard_nobump:CS_RaytracingResolve_a56bfb9c_Wrapped\0"),
            Some("billboard_nobump:CS_RaytracingResolve_a56bfb9c")
        );
        assert_eq!(program_name(b"nothing here"), None);
        assert_eq!(program_name(b"abc_Wrapped"), None);
    }

    #[test]
    fn keeps_both_window_models_without_matching_generic_materials() {
        assert!(of_container("compute", b"CS_DistanceWindowEmissivesCulling_8ff56a6e_Wrapped"));
        assert!(!of_container("pixel", b"PS_DeferredTextured_4dbafe93_Wrapped"));
        assert!(window_draw("2deec721a63fe8a5"));
        assert!(window_draw("7bdefdfde461f6e3"));
        assert!(window_draw("ee41ebc3eb3fbbdc"));
        assert!(window_draw("81749e9de9a48b7b"));
        assert!(window_draw("5661fc67ffeefd94"));
        assert!(!window_draw("7bdefdfde461f6e4"));
        assert!(window_draw_u64(0x2dee_c721_a63f_e8a5));
        assert!(window_draw_u64(0x8174_9e9d_e9a4_8b7b));
        assert!(!window_draw_u64(0x7bde_fdfd_e461_f6e4));
    }

    #[test]
    fn the_chain_is_known_by_name() {
        for n in [
            "g:CS_InitDepthPyramid3x3_0123abcd",
            "CS_DepthPyramid4",
            "PS_DownsampleMinDepth",
            "CS_HiZBuild",
            "CS_HizDownsample",
            "CS_InitBatchCullDispatchArgs",
            "CS_BatchCullInitArgs",
            "CS_InitTotalCulledMeshlets",
            "CS_ClearCulledMeshletOffsets",
            "CS_AllocBatchCSCullOutput",
            "x:CS_BatchCullMeshlets_Prev_deadbeef",
            "CS_Tree_BatchCull",
            "CS_BatchNoCull",
            "CS_Visibility",
            "group:CS_DistanceWindowEmissivesCulling_8ff56a6e",
            "CS_CullMaskPass",
        ] {
            assert!(in_chain(n), "{n}");
        }
        for n in [
            "CS_LodBlend",
            "CS_RaytracingResolve",
            "PS_Visibility2",
            "PS_DistantWindowEmissives",
            "CS_Tonemap_0123abcd",
        ] {
            assert!(!in_chain(n), "{n}");
        }
        assert!(of_container("compute", b"a:CS_Tree_BatchCull_0123abcd_Wrapped"));
        assert!(!of_container("vertex", b"a:CS_Tree_BatchCull_0123abcd_Wrapped"));
        assert!(of_stage(Stage::Compute, b"a:CS_Tree_BatchCull_0123abcd_Wrapped"));
        assert!(of_stage(Stage::Pixel, b"PS_DownsampleMinDepth_0123abcd_Wrapped"));
        assert!(!of_stage(Stage::Vertex, b"a:CS_Tree_BatchCull_0123abcd_Wrapped"));
        assert!(!of_stage(Stage::Mesh, b"a:CS_Tree_BatchCull_0123abcd_Wrapped"));
    }

    #[test]
    fn shadow_and_env_flags_behave_as_expected() {
        assert!(shadow_container(b"\0cascaded:VS_ShadowCaster_1234abcd_Wrapped\0"));
        assert!(!shadow_container(b"\0main:PS_GBuffer_1234abcd_Wrapped\0"));
        assert!(flag_enabled(None));
        assert!(flag_enabled(Some("1")));
        assert!(flag_enabled(Some("true")));
        assert!(!flag_enabled(Some("0")));
        assert!(!flag_enabled(Some("OFF")));
        assert!(!flag_enabled(Some(" false ")));
        assert!(!flag_enabled(Some("no")));
    }
}
