# Changelog

All notable changes to **Ditto** are documented in this file.

## [0.8.0]

Major performance, shader compiler, ray-tracing reflection, stability, and launcher release following `v0.7.3`.

> **Upgrade Note (`render.pack` rebuild required):** This release adds new DXIL shader optimization passes and raw reflection / water ray-cycle shader rules. Players upgrading from `v0.7.3` or earlier should rebuild `render.pack` via **System -> Build shader pack** in Ditto (or `ditto_packer.exe`) to apply the new shader optimizations.

### Performance & Async Compute
- **4-queue D3D12 Async Compute**: Offloads eligible compute and ray-tracing acceleration structure work onto 4 dedicated compute queues with low-fragmentation cross-queue synchronization.
- **CPU command recording & memory**: Pre-warms 100% of graphics PSOs with higher pipeline retention on high-RAM systems, adds async spare texture heap replenishment and an O(1) binned frame allocator, and optimizes hot command-recording and descriptor paths.

### Shader Compiler & `render.pack`
- Added DXIL optimization passes (`finite_legacy_mul`, `wavec_barriers`, `cbv_remat`, and register-pressure tuning) to reduce GPU frame time after rebuilding `render.pack`.
- Added 11 raw reflection shader overrides and 2 water ray-cycle sample-rotation rules, bumping the shader converter revision to `2`.

### DLSS Ray Reconstruction Reflections
- Unified frame-1 raw trace hit-distance capture for sharper, more stable reflections from the first rendered frame.
- Activated Specular Motion Vectors for DLSS Ray Reconstruction with camera history seeding and camera-cut reset handling to reduce reflection ghosting while turning the camera.
- Added roughness broadening (`RR_TOKSVIG`), wet/coat surface handling (`ORDERED_WET`), and retained history / SSR / bilateral hit-distance filtering improvements.

### Stability, Display & Upscalers
- Added stability and bandwidth improvements: lasting culling pipelines (`LARP_CULL_FIRST`), redundant stencil-twin copy elision (`DARNER_TWIN_SAME`), shader-compile memory guards, mission-script null-object protection, and opt-in indirect argument clamping (`DARNER_INDIRECT_CLAMP=1`, off by default for troubleshooting).
- Fixed 16:10 and mismatched aspect-ratio vertical stretching in borderless mode using centered letterbox/pillarbox black bars (1:1 zero-overhead output when aspect ratios match).
- Fixed XeSS Frame Generation deadlock and Streamline fallback, routed upscaler GPU resource releases through a shared fence-deferred retire queue, and added required D3D12 Enhanced Barriers for optional DLSS 5 Neural Rendering.

### Launcher & Security
- Hardened the in-app self-updater with strict SHA-256 verification against `SHA256SUMS.txt`, Zip-Slip safe archive extraction, and user config/cache preservation.
- Fixed concurrent `play.log` file locks, made offline achievement saves concurrency-safe, fixed recursive save backup restore cleanup, and aligned launcher/runtime setting catalogs.

## [0.7.3]

- Added `3840x2400` (4K+ 16:10), `2880x1800` (2.8K 16:10), `5120x2160` (5K2K 21:9), and `3840x1080` (DFHD 32:9) resolutions across the runtime and launcher.
- Added an **Aspect ratio** filter on **Display** with clearer resolution tier/ratio labels.
- Simplified DLSS SR presets to `M`, `L`, `K`, `J`, and `E`, and clarified `rr_preset` (`default` = Auto: Preset F on driver 580+, else E).

## [0.7.2]

- Added auto-check updates and in-app self-updater with bilingual changelog popup and SHA-256 verification.
- Fixed Gallery lightbox flickering and button overlap with dual-buffer crossfade and 3-column navigation.
- Polished interactive animations and 125% DPI layout alignment across all pages.
- Redesigned the in-game achievement unlock toast.

## [0.7.1]

- Fixed Photo Mode PNG capture (`XAppCaptureTakeScreenshotResult` 252-byte Xbox GDK layout), moved HDR10 PQ-to-sRGB conversion off the present thread, and added `R16G16B16A16_FLOAT` scRGB fallback.
- Added legacy `render.pack` detection (< 35,000 programs) on **System** to prompt rebuilding with `ditto_packer.exe`.
- Added an atomic pending flag for zero-overhead idle screenshot checks.

## [0.7.0]

- Added local shader pack generation (`core\ditto_packer.exe`) and compressed `core\render.pipelines.gz` metadata.
- Added urgent texture priority queue (`to_the_front` / `Files::first`) and dual joined mesh+pixel keys.
- Added automatic first-run build and manual shader pack rebuild controls on **System**.