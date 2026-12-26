//! NVIDIA's DLSS in the place of the game's own upscaler.
//!
//! The engine has two ways to make its picture as large as the screen: a temporal one of its own, and AMD's FidelityFX, which the smaller console takes.
//! For the second it calls a library through four functions and says all an upscaler wants to know. Here is what answers them.
//!
//! * [`ffx`]: what the game says, as values.
//! * [`ngx`]: NVIDIA's library.
//! * [`game`]: both together, as the engine calls them.
mod compile;
mod ffx;
mod fsr;
mod game;
pub(crate) mod gbuffer;
mod mask_combine;
mod ngx;
mod nr;
mod retire;
mod rrdecode;
pub(crate) mod rrhit;
mod sharpen;
mod specular_motion;

pub(crate) use game::{
    function, pick, ready, render_scale, render_size, rr_active, rr_denoising,
    set_full_res_reflections, set_neural_rendering, set_neural_rendering_scale, set_preset,
    set_ray_reconstruction, set_rr_hit_filter, set_rr_preset, set_scale, set_sharpener,
    set_sharpening, start,
};
