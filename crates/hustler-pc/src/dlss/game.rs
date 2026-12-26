//! DLSS as the game meets it: the functions it calls for FidelityFX, and which of its two upscalers it takes.
//!
//! The wiring follows LMB 0.8.1 (`apps/larp` and `larp-gpu`, GPL-3.0-or-later; larp-more-better and those it credits).
use std::ffi::c_void;
use std::path::Path;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering::Relaxed};
use std::sync::{Arc, Mutex, MutexGuard, OnceLock, PoisonError};

use larp_game::settings::Target;
use windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT;

use super::ffx::{self, Create, Dispatch};
use super::fsr::{Fsr, FsrContext};
use super::gbuffer;
use super::mask_combine;
use super::ngx::{Feature, Ngx, PRESET_E, Picture, PictureRr, RR_PRESET_DEFAULT, rr_preset_for_driver};
use super::nr;
use super::retire;
use super::rrdecode;
use super::rrhit;
use super::sharpen;
use super::specular_motion;
use crate::render::{self, Recorder};
use crate::streamline::{self, Scene};

const ERROR: u32 = 1;
/// The engine's upscalers: its own temporal one, and FidelityFX.
const OWN: u32 = 6;
const FIDELITY: u32 = 7;
/// Of the engine's caps: the card can do what FidelityFX wants.
const CAPABLE: u8 = 0x40;
/// "quality": the part of the output's width and height that is drawn if nothing is asked for.
const QUALITY: f64 = 2.0 / 3.0;
/// The engine lights its picture in squares of so many pixels.
const GRID: i32 = 16;

static NGX: OnceLock<Arc<Ngx>> = OnceLock::new();
static FSR: OnceLock<Arc<Fsr>> = OnceLock::new();

/// Whether DLSS or FSR answers in this run. It is so from the start or never.
pub(crate) fn ready() -> bool {
    NGX.get().is_some() || FSR.get().is_some()
}

#[cfg(test)]
fn asked(value: Option<&str>) -> bool {
    value.is_some_and(|v| v.trim().eq_ignore_ascii_case("dlss"))
}

/// The part that an `upscaler_mode` name asks for, by the names the settings have for it ("native" is DLAA); `None`: there is no such name.
#[cfg(test)]
fn scale(value: Option<&str>) -> Option<f64> {
    let Some(value) = value.map(str::trim).filter(|v| !v.is_empty()) else { return Some(QUALITY) };
    let mode = larp_game::settings::SETTINGS.iter().find(|s| s.key == "upscaler_mode")?;
    // (The settings' numbers are cut short.)
    let choice = mode.choices.iter().find(|c| c.text.eq_ignore_ascii_case(value))?;
    Some(choice.value as f64)
}

static SCALE: AtomicU64 = AtomicU64::new(0);
static PRESET: AtomicU32 = AtomicU32::new(PRESET_E);
static RR_WANTED: AtomicBool = AtomicBool::new(false);
static RR_PRESET: AtomicU32 = AtomicU32::new(RR_PRESET_DEFAULT);
static RR_DENOISING: AtomicBool = AtomicBool::new(false);

fn scale_now() -> f64 {
    let bits = SCALE.load(Relaxed);
    if bits == 0 { QUALITY } else { f64::from_bits(bits) }
}

/// Active upscaler render scale (`1.0` when native/inactive) used for sampler auto MIP LOD bias.
pub(crate) fn render_scale() -> f32 {
    if !ready() { 1.0 } else { (scale_now() as f32).clamp(0.25, 1.0) }
}

/// Live-updates post-upscale sharpening strength (`0.0`..=`1.0`).
pub(crate) fn set_sharpening(strength: f64) {
    sharpen::set_strength(strength);
}

/// Live-updates post-upscale sharpener filter (`0`=rcas, `1`=cas, `2`=nis->cas).
pub(crate) fn set_sharpener(mode: u32) {
    sharpen::set_mode_index(mode);
}

fn preset_now() -> u32 {
    PRESET.load(Relaxed)
}

fn rr_preset_now() -> (u32, bool) {
    rr_preset_for_driver(RR_PRESET.load(Relaxed), render::nvidia_driver_version())
}

/// Applies a changed `upscaler_mode` choice without restarting.
pub(crate) fn set_scale(scale: f64) {
    SCALE.store(scale.to_bits(), Relaxed);
}

/// Applies a changed `dlss_preset` choice without restarting.
pub(crate) fn set_preset(preset: u32) {
    PRESET.store(preset.clamp(1, 15), Relaxed);
}

/// Enables or disables DLSS Ray Reconstruction live.
pub(crate) fn set_ray_reconstruction(on: bool) {
    let prev = RR_WANTED.swap(on, Relaxed);
    if on {
        if ready() && NGX.get().is_some_and(|n| n.rr_available()) {
            gbuffer::watch(true);
            rrhit::watch(true);
            rrdecode::prepare();
            mask_combine::prepare();
        }
    } else if prev {
        RR_DENOISING.store(false, Relaxed);
        gbuffer::watch(false);
        rrhit::watch(false);
        rrdecode::clear();
        mask_combine::clear();
        specular_motion::clear();
    }
}

/// Applies a changed `rr_preset` choice without restarting.
pub(crate) fn set_rr_preset(preset: u32) {
    RR_PRESET.store(preset, Relaxed);
}

/// Applies a changed `rr_hit_filter` choice without restarting (`0`=bilateral3, `1`=nearest, `2`=legacy).
pub(crate) fn set_rr_hit_filter(mode: u32) {
    rrdecode::set_hit_filter(mode);
}

/// Forwards full-res reflection state from `engine::rt_reflections` to `rrhit`.
pub(crate) fn set_full_res_reflections(full: bool) {
    rrhit::set_full_res_reflections(full);
}

/// Whether DLSS Ray Reconstruction is both available and requested.
pub(crate) fn rr_active() -> bool {
    RR_WANTED.load(Relaxed) && NGX.get().is_some_and(|n| n.rr_available())
}

/// Whether DLSS Ray Reconstruction actually evaluated the most recent frame.
pub(crate) fn rr_denoising() -> bool {
    RR_DENOISING.load(Relaxed)
}

fn preset_letter(preset: u32) -> char {
    char::from(b'A' + (preset.clamp(1, 15) as u8 - 1))
}

fn rr_preset_label(preset: u32) -> &'static str {
    match preset {
        0 => "default",
        4 => "D",
        5 => "E",
        6 => "F",
        _ => "custom",
    }
}

fn parse_env_rr_preset(raw: &str) -> Option<u32> {
    match raw.trim().to_ascii_lowercase().as_str() {
        "" | "default" | "auto" | "0" => Some(0),
        "d" | "4" => Some(4),
        "e" | "5" => Some(5),
        "f" | "6" => Some(6),
        _ => None,
    }
}

/// Enables or disables DLSS 5 Neural Rendering live.
pub(crate) fn set_neural_rendering(on: bool) {
    nr::set_enabled(on);
}

/// Sets the DLSS 5 Neural Rendering model resolution multiplier (`0.5`..=`1.0`).
pub(crate) fn set_neural_rendering_scale(scale: f32) {
    nr::set_scale(scale);
}

/// Starts DLSS (`upscaler = dlss`) or AMD FSR (`upscaler = fsr`). Whatever is wrong, the game keeps
/// its own TAAU upscaler and the log explains why.
pub(crate) fn start(program: &Path, data: &Path) {
    nr::init(program);
    let choice = crate::settings::wanted(Target::Upscaler);
    if choice == Some(2.0) {
        let started = render::device()
            .ok_or_else(|| "there is no device".to_owned())
            .and_then(|device| Fsr::start(&device, program));
        match started {
            Ok(fsr) => {
                tracing::info!("FSR: active ({}); render scale {:.3}", fsr.summary(), scale_now());
                let _ = FSR.set(Arc::new(fsr));
            }
            Err(why) => tracing::warn!("FSR: not in this run, the game's own upscaler (TAA) stays: {why}"),
        }
        return;
    }
    if choice != Some(1.0) {
        return;
    }
    if crate::settings::wanted(Target::RrPreset).is_none()
        && let Ok(raw) = std::env::var("LARP_DLSS_RR_PRESET").or_else(|_| std::env::var("LARP_RR_PRESET"))
        && let Some(p) = parse_env_rr_preset(&raw)
    {
        RR_PRESET.store(p, Relaxed);
    }
    let started = render::device().ok_or_else(|| "there is no device".to_owned()).and_then(|device| Ngx::start(&device, &program.join("dlss"), data));
    match started {
        Ok(ngx) => {
            let rr_ok = ngx.rr_available();
            let _ = NGX.set(Arc::new(ngx));
            sharpen::prepare();
            let (eff_rr, downgraded) = rr_preset_now();
            tracing::info!(
                "DLSS: it is there; {:.3} of the output's width and height is drawn (1: DLAA), preset {}",
                scale_now(),
                preset_letter(preset_now())
            );
            if RR_WANTED.load(Relaxed) {
                if rr_ok {
                    gbuffer::watch(true);
                    rrhit::watch(true);
                    rrdecode::prepare();
                    mask_combine::prepare();
                    tracing::info!(
                        "DLSS Ray Reconstruction: enabled (preset {}{}, driver {:?})",
                        rr_preset_label(eff_rr),
                        if downgraded { ", downgraded from F/default for driver < 580.00" } else { "" },
                        render::nvidia_driver_version(),
                    );
                } else {
                    tracing::warn!("DLSS Ray Reconstruction: requested but unavailable; using DLSS Super Resolution");
                }
            }
        }
        Err(why) => tracing::warn!("DLSS: not in this run, the game's own upscaler (TAA) stays: {why}"),
    }
}

/// Which upscaler the engine takes, of what it picked.
pub(crate) fn pick(picked: u32, caps: u8, ready: bool) -> u32 {
    let answer = match (picked, ready) {
        (OWN, true) if caps & CAPABLE != 0 => FIDELITY,
        // (Of the smaller console's there is only the console's program.)
        (FIDELITY, false) => OWN,
        (other, _) => other,
    };
    if ready {
        static SAID: AtomicBool = AtomicBool::new(false);
        if !SAID.swap(true, Relaxed) {
            tracing::info!("DLSS: the engine picked upscaler {picked} (caps {caps:#x}) and gets {answer} (7: DLSS, 6: its own TAA)");
        }
    }
    answer
}

/// How large the engine draws for an output of this size.
pub(crate) fn render_size(output: [i32; 2]) -> [i32; 2] {
    let scale = scale_now();
    let drawn = size(output, scale);
    let mut last = lock(&SHOWN_SIZE);
    if *last != Some((output, drawn)) {
        *last = Some((output, drawn));
        tracing::info!("DLSS: output {output:?} is drawn at {drawn:?} (scale {scale:.3})");
    }
    drawn
}

static SHOWN_SIZE: Mutex<Option<([i32; 2], [i32; 2])>> = Mutex::new(None);

fn size(output: [i32; 2], scale: f64) -> [i32; 2] {
    // (Without scaling it is every line, also of an output that is no whole number of squares.)
    let grid = if scale == 1.0 { 1 } else { GRID };
    output.map(|side| (((f64::from(side) * scale / f64::from(grid)).round() as i32).min(side / grid)).max(1) * grid)
}

/// Ours in the place of a function of the FidelityFX library.
pub(crate) fn function(name: &str) -> Option<usize> {
    match name {
        "ffxCreateContext" => Some(create as *const () as usize),
        "ffxDestroyContext" => Some(destroy as *const () as usize),
        "ffxQuery" => Some(query as *const () as usize),
        "ffxDispatch" => Some(dispatch as *const () as usize),
        _ => None,
    }
}

/// What the engine has as its FidelityFX context.
struct Context {
    of: Create,
    feature: Mutex<Option<Feature>>,
    fsr: Mutex<Option<FsrContext>>,
}

fn lock<T>(of: &Mutex<T>) -> MutexGuard<'_, T> {
    of.lock().unwrap_or_else(PoisonError::into_inner)
}

/// The least and the greatest place within a pixel that pictures were drawn at, across and down. DLSS makes its detail of their being different.
struct Places([f32; 4]);
static PLACES: Mutex<Places> = Mutex::new(Places::NONE);

impl Places {
    const NONE: Places = Places([f32::MAX, f32::MIN, f32::MAX, f32::MIN]);

    fn add(&mut self, [x, y]: [f32; 2]) {
        let [a, b, c, d] = self.0;
        self.0 = [a.min(x), b.max(x), c.min(y), d.max(y)];
    }

    /// Whether they go through a good part of a pixel both ways.
    fn wander(&self) -> bool {
        let [a, b, c, d] = self.0;
        b - a > 0.5 && d - c > 0.5
    }
}

/// Says a thing the first time only.
fn once(said: &AtomicBool, why: impl FnOnce() -> String) {
    if !said.swap(true, Relaxed) {
        tracing::warn!("DLSS: {}", why());
    }
}

extern "system" fn create(to: *mut *mut c_void, desc: *const u8, _memory: *const c_void) -> u32 {
    if to.is_null() {
        return ffx::PARAMETER;
    }
    // SAFETY: the engine's call: a description of FidelityFX's, and the place for its context.
    match unsafe { Create::read(desc) } {
        Ok(of) => {
            tracing::info!("DLSS: the game makes its upscaler: {of:?}");
            let context = Box::new(Context { of, feature: Mutex::default(), fsr: Mutex::default() });
            // SAFETY: as above.
            unsafe { to.write(Box::into_raw(context).cast()) };
            ffx::OK
        }
        Err(code) => {
            static SAID: AtomicBool = AtomicBool::new(false);
            once(&SAID, || format!("an upscaler of a kind that is not known here ({code})"));
            code
        }
    }
}

extern "system" fn destroy(at: *mut *mut c_void, _memory: *const c_void) -> u32 {
    // SAFETY: the engine's place for its context, with what `create` put there.
    let context = if at.is_null() { std::ptr::null_mut() } else { unsafe { at.replace(std::ptr::null_mut()) } };
    if context.is_null() {
        return ffx::PARAMETER;
    }
    // SAFETY: as above; the engine is done with it.
    let context = unsafe { Box::from_raw(context.cast::<Context>()) };
    retire::defer(context.feature.into_inner().unwrap_or_else(PoisonError::into_inner));
    retire::defer(context.fsr.into_inner().unwrap_or_else(PoisonError::into_inner));
    nr::clear();
    rrdecode::clear();
    mask_combine::clear();
    rrhit::clear();
    specular_motion::clear();
    sharpen::clear();
    retire::drain();
    ffx::OK
}

extern "system" fn query(_at: *mut *mut c_void, desc: *mut u8) -> u32 {
    // SAFETY: the engine's call: a description with places for the answers.
    let code = unsafe { ffx::answer(desc) };
    if code != ffx::OK {
        static SAID: AtomicBool = AtomicBool::new(false);
        once(&SAID, || format!("a question that is not answered ({code})"));
    }
    code
}

extern "system" fn dispatch(at: *mut *mut c_void, desc: *const u8) -> u32 {
    static MADE: AtomicU64 = AtomicU64::new(0);
    static FAILED: AtomicU64 = AtomicU64::new(0);
    // SAFETY: the engine's place for its context, with what `create` put there; it lives until `destroy`.
    let context = unsafe { at.as_ref().and_then(|c| c.cast::<Context>().as_ref()) };
    let Some(context) = context else { return ffx::PARAMETER };
    // SAFETY: the engine's call.
    let of = match unsafe { Dispatch::read(desc) } {
        Ok(of) => of,
        Err(code) => return code,
    };
    let mut done = Err("it stopped in the middle".to_owned());
    if !render::for_list(of.list, |r| done = picture(r, context, &of)) {
        done = Err(format!("the list {:#x} is of no context that is known", of.list));
    }
    retire::drain();
    match done {
        Ok(()) => {
            let n = MADE.fetch_add(1, Relaxed) + 1;
            let mut places = lock(&PLACES);
            places.add(of.jitter);
            if n == 1 || n == 200 || n.is_multiple_of(3000) {
                let well = if n == 1 { "only one yet" } else if places.wander() { "they wander as they should" } else { "THEY HARDLY WANDER" };
                tracing::info!("DLSS: {n} pictures made, {} failed; places within a pixel {:?}: {well}", FAILED.load(Relaxed), places.0);
                *places = Places::NONE;
            }
            ffx::OK
        }
        Err(why) => {
            FAILED.fetch_add(1, Relaxed);
            static SAID: AtomicBool = AtomicBool::new(false);
            once(&SAID, || format!("a picture is missing: {why}. What the game said: {of:?}"));
            ERROR
        }
    }
}

/// Records one picture into the engine's context.
fn picture(r: &mut Recorder, context: &Context, of: &Dispatch) -> Result<(), String> {
    if let Some(fsr) = FSR.get() {
        return picture_fsr(r, context, of, fsr);
    }
    let ngx = NGX.get().ok_or("it was never started")?;
    let output = if of.upscale.contains(&0) { context.of.most_output } else { of.upscale };
    r.end();
    // SAFETY: the engine's call, on the thread that has the context.
    unsafe { r.barriers() };
    let renderer = r.renderer();
    let texture = |object: usize, written: bool, what: &str| renderer.texture(object, written).ok_or_else(|| format!("no texture for the {what} ({object:#x})"));
    let colour = texture(of.colour, false, "colour")?;
    let depth = texture(of.depth, false, "depth")?;
    let motion = texture(of.motion, false, "motion")?;
    let exposure = (of.exposure != 0).then(|| texture(of.exposure, false, "exposure")).transpose()?;
    let reactive = (of.reactive != 0).then(|| renderer.texture(of.reactive, false)).flatten();
    let transparency = (of.transparency != 0 && of.transparency != of.reactive).then(|| renderer.texture(of.transparency, false)).flatten();
    let to = texture(of.output, true, "output")?;
    let frame = renderer.ends.all();
    let rr_on = rr_active();
    let gb = if rr_on { gbuffer::take(of.render, frame) } else { None };
    let gpu_cam = if rr_on { rrhit::take_camera(frame) } else { None };
    let use_rr = gb.is_some() && gpu_cam.is_some() && rrdecode::ready();
    let mut feature = lock(&context.feature);
    static SAID: AtomicBool = AtomicBool::new(false);
    if !SAID.swap(true, Relaxed) {
        let formats = [&colour, &depth, &motion, &to].map(|t| t.format);
        tracing::info!("DLSS: the first picture: {of:?}; formats of colour, depth, motion and output: {formats:?}, exposure {:?}", exposure.as_ref().map(|t| t.format));
    }
    let (rr_preset, _) = rr_preset_now();
    let want_preset = if use_rr { rr_preset } else { preset_now() };
    let fits = feature.as_ref().is_some_and(|f| f.is_rr == use_rr && f.render == of.render && f.output == output && f.preset == want_preset);
    if !fits {
        retire::defer(feature.take());
    }
    let mut textures: Vec<_> = [Some(&colour), Some(&depth), Some(&motion), exposure.as_ref(), Some(&to)].into_iter().flatten().cloned().collect();
    if let Some(cap) = &gb
        && use_rr
    {
        textures.extend([cap.albedo.clone(), cap.normals.clone(), cap.specular.clone(), cap.depth.clone()]);
        if let Some(r_tex) = &reactive {
            textures.push(r_tex.clone());
        }
        if let Some(t_tex) = &transparency {
            textures.push(t_tex.clone());
        }
    }
    let device = renderer.device.clone();
    let mut done = Ok(());
    // SAFETY: as above.
    let recorded = unsafe {
        r.aside(&textures, |list| {
            done = (|| {
                let mut reset = of.reset || !fits;
                if use_rr
                    && let (Some(cap), Some(cam)) = (&gb, &gpu_cam)
                {
                    let (view_to_clip, proj_scale) = rrhit::view_to_clip_lh(cam.scale, of.render, of.planes, of.angle, context.of.depth_inverted);
                    // Create the DLSS-RR feature BEFORE sampling the hit-distance snapshot so concurrent
                    // reflection passes running during first-frame feature compilation land before lookup.
                    let created_rr = feature.is_none();
                    if created_rr {
                        *feature = Some(ngx.feature_rr(list, &context.of, of.render, output, rr_preset)?);
                    }
                    let hit_snap = rrhit::take_snapshot(frame);
                    // Use engine camera-cut reset (`of.reset`), not NGX feature-creation reset (`!fits`),
                    // so specular MV activates immediately on RR creation/recreation when prior camera history exists.
                    let spec_mv_mat = specular_motion::advance(cam.world_to_view_lh, view_to_clip, of.render, frame, of.reset);
                    match rrdecode::prepare_record(
                        &device,
                        cap,
                        &depth.resource,
                        DXGI_FORMAT(depth.format as i32),
                        &motion.resource,
                        DXGI_FORMAT(motion.format as i32),
                        of.motion_scale,
                        of.render,
                        context.of.depth_inverted,
                        of.planes,
                        cam,
                        proj_scale,
                        hit_snap.as_ref(),
                        spec_mv_mat,
                    ) {
                        Ok(dec) => {
                            let mask_prep = mask_combine::prepare_rr(
                                &device,
                                &colour.resource,
                                DXGI_FORMAT(colour.format as i32),
                                [colour.title.width as u32, colour.title.height],
                                of.render,
                                reactive.as_ref().map(|t| (&t.resource, DXGI_FORMAT(t.format as i32), [t.title.width as u32, t.title.height])),
                                transparency.as_ref().map(|t| (&t.resource, DXGI_FORMAT(t.format as i32), [t.title.width as u32, t.title.height])),
                            );
                            // SAFETY: merged entry/exit barriers serialize both dispatches before DLSS-RR reads their outputs.
                            rrdecode::dispatch_with_mask(list, &dec, mask_prep.as_ref());
                            let (decoded, has_hit, has_specular_mv) = (dec.outputs, dec.has_hit, dec.has_specular_mv);
                            let prep = mask_prep.map_or(mask_combine::Prep { mask: None, color: None }, |m| m.prep);
                            if created_rr {
                                tracing::info!(
                                    "DLSS Ray Reconstruction: made for {:?} to {output:?} (preset {}, hit={has_hit}, specular_mv={has_specular_mv})",
                                    of.render,
                                    rr_preset_label(rr_preset)
                                );
                            }
                            let rr_feat = feature.as_ref().ok_or("it is not made")?;
                            let rr_pic = PictureRr {
                                colour: prep.color.as_ref().unwrap_or(&colour.resource),
                                depth: &depth.resource,
                                motion: if has_specular_mv { &decoded.specular_mv } else { &motion.resource },
                                exposure: exposure.as_ref().map(|t| &t.resource),
                                diffuse_albedo: &decoded.albedo,
                                specular_albedo: &decoded.specular,
                                normals: &decoded.normal_roughness,
                                hit_distance: has_hit.then_some(&decoded.hit_distance),
                                bias_mask: prep.mask.as_ref(),
                                output: &to.resource,
                                jitter: of.jitter,
                                motion_scale: of.motion_scale,
                                render: of.render,
                                pre_exposure: of.pre_exposure,
                                frame_ms: of.frame_ms,
                                reset,
                                world_to_view: cam.world_to_view_lh,
                                view_to_clip,
                            };
                            match rr_feat.evaluate_rr(list, &rr_pic) {
                                Ok(()) => {
                                    RR_DENOISING.store(true, Relaxed);
                                    sharpen::apply(&device, list, &to.resource, DXGI_FORMAT(to.format as i32), output, context.of.hdr);
                                    static SAID_RR: AtomicBool = AtomicBool::new(false);
                                    if !SAID_RR.swap(true, Relaxed) {
                                        tracing::info!(
                                            has_hit,
                                            has_specular_mv,
                                            bias_mask = prep.mask.is_some(),
                                            sanitized_color = prep.color.is_some(),
                                            "DLSS Ray Reconstruction: first frame evaluated successfully"
                                        );
                                    }
                                    static SAID_SPEC_MV: AtomicBool = AtomicBool::new(false);
                                    if has_specular_mv && !SAID_SPEC_MV.swap(true, Relaxed) {
                                        tracing::info!(
                                            render = ?of.render,
                                            has_hit,
                                            has_specular_mv,
                                            "DLSS Ray Reconstruction: specular motion vectors active (u4)"
                                        );
                                    }
                                    let scene = Scene {
                                        drawn: of.render,
                                        jitter: of.jitter,
                                        motion_scale: of.motion_scale,
                                        planes: of.planes,
                                        angle: of.angle,
                                        depth_inverted: context.of.depth_inverted,
                                        motion_jittered: context.of.jittered_motion,
                                        reset,
                                    };
                                    streamline::describe(list, &depth.resource, &motion.resource, &scene);
                                    return Ok(());
                                }
                                Err(why) => {
                                    static SAID_RR_FAIL: AtomicBool = AtomicBool::new(false);
                                    once(&SAID_RR_FAIL, || format!("Ray Reconstruction eval failed, falling back to SR: {why}"));
                                    retire::defer(feature.take());
                                    reset = true;
                                }
                            }
                        }
                        Err(why) => {
                            static SAID_DEC_FAIL: AtomicBool = AtomicBool::new(false);
                            once(&SAID_DEC_FAIL, || format!("rrdecode failed, falling back to SR: {why}"));
                            retire::defer(feature.take());
                            reset = true;
                        }
                    }
                }
                RR_DENOISING.store(false, Relaxed);
                // Keep camera history warm while RR is requested but waiting on `rrdecode` compile
                // or a G-buffer frame so the first RR frame has a valid previous camera immediately.
                if rr_on
                    && !use_rr
                    && let Some(cam) = gpu_cam
                {
                    let (view_to_clip, _) = rrhit::view_to_clip_lh(cam.scale, of.render, of.planes, of.angle, context.of.depth_inverted);
                    let _ = specular_motion::advance(cam.world_to_view_lh, view_to_clip, of.render, frame, of.reset);
                }
                if feature.as_ref().is_some_and(|f| f.is_rr) {
                    retire::defer(feature.take());
                    reset = true;
                }
                let sr_preset = preset_now();
                if feature.is_none() {
                    *feature = Some(ngx.feature(list, &context.of, of.render, output, sr_preset)?);
                    tracing::info!("DLSS: made for {:?} to {output:?} (preset {})", of.render, preset_letter(sr_preset));
                }
                let feature = feature.as_ref().ok_or("it is not made")?;
                let picture = Picture {
                    colour: &colour.resource,
                    depth: &depth.resource,
                    motion: &motion.resource,
                    exposure: exposure.as_ref().map(|t| &t.resource),
                    output: &to.resource,
                    jitter: of.jitter,
                    motion_scale: of.motion_scale,
                    render: of.render,
                    pre_exposure: of.pre_exposure,
                    frame_ms: of.frame_ms,
                    reset,
                };
                feature.evaluate(list, &picture)?;
                sharpen::apply(&device, list, &to.resource, DXGI_FORMAT(to.format as i32), output, context.of.hdr);
                if nr::enabled() {
                    let _ = nr::apply(ngx, &device, list, &to.resource, &depth.resource, &motion.resource, output, picture.reset);
                }
                let scene = Scene {
                    drawn: of.render,
                    jitter: of.jitter,
                    motion_scale: of.motion_scale,
                    planes: of.planes,
                    angle: of.angle,
                    depth_inverted: context.of.depth_inverted,
                    motion_jittered: context.of.jittered_motion,
                    reset: picture.reset,
                };
                streamline::describe(list, &depth.resource, &motion.resource, &scene);
                Ok(())
            })();
        })
    };
    if recorded { done } else { Err("there is no list for it".into()) }
}

/// Records one picture through AMD FidelityFX Super Resolution.
fn picture_fsr(r: &mut Recorder, context: &Context, of: &Dispatch, fsr: &Arc<Fsr>) -> Result<(), String> {
    let output = if of.upscale.contains(&0) { context.of.most_output } else { of.upscale };
    r.end();
    // SAFETY: the engine's call, on the thread that has the context.
    unsafe { r.barriers() };
    let renderer = r.renderer();
    let texture = |object: usize, written: bool, what: &str| {
        renderer.texture(object, written).ok_or_else(|| format!("no texture for the {what} ({object:#x})"))
    };
    let colour = texture(of.colour, false, "colour")?;
    let depth = texture(of.depth, false, "depth")?;
    let motion = texture(of.motion, false, "motion")?;
    let exposure = (of.exposure != 0).then(|| texture(of.exposure, false, "exposure")).transpose()?;
    let reactive = (of.reactive != 0).then(|| renderer.texture(of.reactive, false)).flatten();
    let transparency = (of.transparency != 0 && of.transparency != of.reactive)
        .then(|| renderer.texture(of.transparency, false))
        .flatten();
    let to = texture(of.output, true, "output")?;
    let mut fsr_ctx = lock(&context.fsr);
    let fits = fsr_ctx.as_ref().is_some_and(|c| c.render == of.render && c.output == output);
    if !fits {
        retire::defer(fsr_ctx.take());
        *fsr_ctx = Some(fsr.create_context(&context.of, of.render, output)?);
    }
    let sharpness = crate::settings::wanted(Target::Sharpening).unwrap_or(0.2) as f32;
    let textures: Vec<_> = [
        Some(&colour),
        Some(&depth),
        Some(&motion),
        exposure.as_ref(),
        reactive.as_ref(),
        transparency.as_ref(),
        Some(&to),
    ]
    .into_iter()
    .flatten()
    .cloned()
    .collect();
    let mut done = Ok(());
    // SAFETY: as above; all referenced resources stay alive through the recorded command list.
    let recorded = unsafe {
        r.aside(&textures, |list| {
            done = (|| {
                let ctx = fsr_ctx.as_mut().ok_or("FSR context missing")?;
                let reset = of.reset || !fits;
                let res = [
                    Some(&colour.resource),
                    Some(&depth.resource),
                    Some(&motion.resource),
                    exposure.as_ref().map(|t| &t.resource),
                    reactive.as_ref().map(|t| &t.resource),
                    transparency.as_ref().map(|t| &t.resource),
                    Some(&to.resource),
                ];
                fsr.dispatch(ctx, list, of, res, sharpness, reset)?;
                let scene = Scene {
                    drawn: of.render,
                    jitter: of.jitter,
                    motion_scale: of.motion_scale,
                    planes: of.planes,
                    angle: of.angle,
                    depth_inverted: context.of.depth_inverted,
                    motion_jittered: context.of.jittered_motion,
                    reset,
                };
                streamline::describe(list, &depth.resource, &motion.resource, &scene);
                Ok(())
            })();
        })
    };
    if recorded { done } else { Err("there is no list for it".into()) }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_dlss_asks_for_it() {
        assert!(asked(Some("dlss")) && asked(Some(" DLSS ")));
        for other in [None, Some(""), Some("off"), Some("fsr"), Some("1")] {
            assert!(!asked(other), "{other:?}");
        }
    }

    #[test]
    fn the_engine_gets_dlss_only_where_it_is_ready() {
        assert_eq!(pick(6, 0x40, true), 7);
        assert_eq!(pick(7, 0x40, true), 7);
        assert_eq!(pick(6, 0x00, true), 6);
        assert_eq!(pick(6, 0x40, false), 6);
        assert_eq!(pick(7, 0x40, false), 6);
        for other in [0, 1, 5, 8] {
            assert_eq!((pick(other, 0x40, true), pick(other, 0x40, false)), (other, other));
        }
    }

    #[test]
    fn places_that_stay_are_noticed() {
        let mut p = Places::NONE;
        assert!(!p.wander());
        (0..18).for_each(|_| p.add([-0.0, -0.0]));
        assert!(!p.wander());
        p.add([-0.4, -0.45]);
        p.add([0.4, 0.1]);
        assert!(p.wander());
        assert_eq!(p.0, [-0.4, 0.4, -0.45, 0.1]);
    }

    #[test]
    fn each_mode_has_its_size() {
        let of = |mode, output| size(output, scale(mode).unwrap());
        assert_eq!(of(None, [3840, 2160]), [2560, 1440]);
        assert_eq!(of(Some("quality"), [2560, 1440]), [1712, 960]);
        assert_eq!(of(Some(" Native "), [3840, 2160]), [3840, 2160]);
        assert_eq!(of(Some("native"), [1920, 1080]), [1920, 1080]);
        assert_eq!(of(Some("balanced"), [3840, 2160]), [2224, 1248]);
        assert_eq!(of(Some("performance"), [3840, 2160]), [1920, 1088]);
        assert_eq!(of(None, [8, 8]), [16, 16]);
        assert_eq!(scale(Some("best")), None);
    }

    #[test]
    fn the_game_may_say_nothing_at_all() {
        let nowhere = std::ptr::null_mut();
        assert_eq!(create(nowhere, std::ptr::null(), std::ptr::null()), ffx::PARAMETER);
        assert_eq!(destroy(nowhere, std::ptr::null()), ffx::PARAMETER);
        assert_eq!(dispatch(nowhere, std::ptr::null()), ffx::PARAMETER);
        assert_eq!(query(nowhere, std::ptr::null_mut()), ffx::PARAMETER);
        let mut empty = std::ptr::null_mut();
        assert_eq!(destroy(&mut empty, std::ptr::null()), ffx::PARAMETER);
        assert_eq!(dispatch(&mut empty, std::ptr::null()), ffx::PARAMETER);
        assert_eq!(function("ffxConfigure"), None);
    }
}
