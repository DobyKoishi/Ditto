<p align="center">
  <img src="launcher/src/Ditto.App/Assets/DittoIcon.png" alt="Ditto" width="112" height="112" />
</p>

<h1 align="center">Ditto</h1>

<p align="center">
  A tuned Windows x64 Xbox Series compatibility layer with a native WinUI 3 desktop interface.
  <br />
  <strong>v0.7.3</strong> · Windows 10/11 x64 · GPL-3.0-or-later · <a href="README.zh-CN.md">简体中文</a>
</p>

<p align="center">
  <img src="docs/images/home-dark.png" alt="Ditto Home Dashboard" width="900" />
</p>

---

Ditto runs supported Xbox Series game files (build `1.0.2.1`) natively on Windows 10/11 x64. It combines a tuned Hustler / larp runtime (local shader pack generation, urgent texture streaming, DLSS Ray Reconstruction, raw reflections, Photo Mode screenshots, and offline achievements) with a bilingual WinUI 3 desktop launcher (`Ditto.exe`).

> **Legal notice:** This repository and its releases do **not** include game files, game assets, saves, shader caches, or proprietary SDK binaries (DLSS, Streamline, FSR, XeSS, ReShade). Supply your own copy of the title and optional third-party runtimes.

## Screenshots

### Desktop interface (Dark & Light)

| Graphics (Dark) | Graphics (Light) |
| :---: | :---: |
| ![Graphics Dark](docs/images/graphics-dark.png) | ![Graphics Light](docs/images/graphics-light.png) |

| First-run Welcome | Setup & Hardware Detection |
| :---: | :---: |
| ![OOBE Welcome](docs/images/oobe-welcome.png) | ![OOBE Setup](docs/images/oobe-setup.png) |

### In-game rendering (2560x1440, DLSS Quality, Ray Reconstruction + Raw Reflections)

| Reflections showcase | Daylight gameplay |
| :---: | :---: |
| ![In-game reflections](docs/images/ingame-reflections.jpg) | ![In-game daylight gameplay](docs/images/ingame-gameplay.jpg) |

## Benchmarks (Native FPS, Frame Generation OFF)

Measured on Windows 11 x64 with **AMD Ryzen 5 5600X**, **16 GB RAM**, **NVIDIA GeForce RTX 4070 SUPER (12 GB)**, Driver **621.47**.

Common matched settings across all runs:
- Isolated copy of the same save slot (`SARC0015/v1316`)
- `2560x1440` borderless, HDR on, `DLSS Quality` (internal `1712x960`), `CAS 0.2`, **Frame Generation OFF** (pure native rendered FPS)
- `Ray Reconstruction` ON, `Raw Reflections` ON, `Full Reflections` ON, `Texture Detail: Full`
- Matched shadows/GI/reflection quality tiers (`low` sun/local/RT shadows, `medium` soft shadows, `high` GI/lighting/water/timecycle, `ultra` reflections)

| Build / Scenario | Draws/frame | Native FPS | Median Frame Time | p95 / p99 | VRAM (Used / Budget) | Notes |
| :--- | :---: | :---: | :---: | :---: | :---: | :--- |
| **Ditto v0.7.0 PGO (local pack, warmed)** | - | **45.5 to 47.7** | **20.7 ms** | - / **26.4 ms** | 9,188 / 10,128 MB | `ditto_packer.exe` pack, `0` missing programs, `Errors: 0` |
| **Ditto v0.7.0 PGO (`bench3way`)** | 4,641 - 4,736 | **40.0 to 41.5** | **23.9 to 24.9 ms** | - / **28.1 to 34.6 ms** | 9,055-9,075 / 10,165 MB | Urgent texture queue + dual joined keys (`0` panics, `0` vain waits) |
| **Ditto v0.5.0 PGO (`testspot`)** | 5,248 | **44.7 to 46.1** | **21.4 to 21.6 ms** | 24.8-27.5 / 29.5-32.5 ms | 10,100-10,110 / 10,528 MB | Fixed `testspot` camera, flat pacing, 0 panics |
| **Ditto v0.5.0 PGO (`LARP_RR_RAW_NO_SSR=0`)** | 4,594 - 4,689 | **40.7 to 42.5** | **23.3 to 24.7 ms** | 29.2-31.8 / 31.4-34.6 ms | 9,058-9,093 / 10,396-10,421 MB | Same draw load as LMB 0.8.1 (**+7.0 to +8.1 fps**) |
| **Ditto v0.5.0 PGO (default `NO_SSR=1`)** | 5,262 - 5,356 | **35.2 to 37.0** | **26.8 to 28.6 ms** | 30.1-33.0 / 31.4-45.5 ms | - | Suppresses SSR ghosting under Beer RR; still ahead of LMB with ~650 more draws/frame |
| **LMB 0.8.1** | 4,621 - 4,683 | **33.7 to 34.4** | **28.9 to 29.6 ms** | 31.9-33.0 / 33.2-38.0 ms | 8,159-8,517 / 10,035-10,096 MB | Steady-state after warming 8,932 startup pipelines |
| **VODKA 0.9.2** | - | Not measured | - | - | - | Headless run remained on menu prewarming `30,836 -> 27,538` pipelines (~40/s) before timeout |

> **Why portable AVX2 + PGO matters:** Building `hustler_game.dll` with PGO and portable `+avx2,+fma,+bmi1,+bmi2` flags recovered roughly **+4 to +5 fps** compared to non-PGO release builds while staying compatible across modern x86-64 CPUs (no `target-cpu=native`).

## Download & Quick Start

1. Download **`Ditto-v0.7.3-win-x64.zip`** from the [Releases](https://github.com/DobyKoishi/Ditto/releases/latest) page (verify with `SHA256SUMS.txt` if desired).
2. Extract to a folder outside `Program Files` (for example `D:\Ditto\`).
3. Ensure the [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0) is installed. Windows App Runtime is already bundled with the app.
4. Open `Ditto.exe`:
   - On first launch, the setup flow automatically detects nearby game folders (`game_scarlett_master.exe`), runtime binaries (`hustler.exe` or `ditto-core.exe`), and existing **Ditto**, **VODKA**, or **LMB** installs.
   - If you import from VODKA or LMB, Ditto copies settings, saves, and bindings into its own folder without modifying your original setup.
   - The included `core\` folder contains portable AVX2 + PGO **`hustler_game.dll`**, **`hustler_builder.exe`**, **`ditto_packer.exe`**, **`D3D12\D3D12Core.dll`**, **`bindings.ini`**, and compressed **`render.pipelines.gz`** metadata (~1.16 MB, zero game-derived shader binaries).
   - On first run (or via **System -> Build shader pack**), Ditto extracts `render.pipelines`, builds **`hustler.exe`** from your `game_scarlett_master.exe`, and compiles **`render.pack`** locally from your own game files with **`ditto_packer.exe`** (resumable if cancelled; auto-selects NVIDIA, AMD, or Intel target flags).
   - If you already have `hustler-by-cointoss\bin\`, drop `core\hustler_game.dll` into it (back up the original first), keep your existing `render.pack` / `render.pipelines`, and point Ditto Settings to `bin\hustler.exe`.
5. Pick a graphics preset on **Home**, complete the one-time **Compile pipelines** step (recommended before your first session and after GPU driver updates), and click **Play**.

While playing:
- **F9**: performance overlay
- **F10**: in-game settings menu

## What's New in v0.7.3

- **4K 16:10 and expanded resolutions**: Added `3840x2400` (4K+ 16:10), `2880x1800` (2.8K 16:10), `5120x2160` (5K2K 21:9), and `3840x1080` (DFHD 32:9) to both the runtime (`larp-game`) and launcher.
- **Aspect ratio selector & clearer labels**: Added an **Aspect ratio** filter (`All Ratios`, `16:9`, `16:10`, `21:9 / 24:10`, `32:9`) above **Resolution** on **Display** that filters the list and switches to the closest matching tier. Resolution entries now include tier and aspect ratio (for example `3840×2400 · 4K+ (16:10)`), and `default` explicitly reads as `Profile Default`.
- **Simplified DLSS SR & RR presets**: Removed obsolete DLSS SR preset letters (`A`–`D`, `F`–`I`, `N`, `O`) and ambiguous `default`, keeping `M` (Recommended Gen-2), `L` (Ultra Perf), `K` (Gen-1 Crisp), `J` (Gen-1 Stable), and `E` (Legacy CNN). Clarified `rr_preset` labels so `default` explicitly explains `Auto (F 580+, else E)` alongside `F`, `E`, and `D`.

## What's New in v0.7.2

- **Auto-check updates & in-app self-updater**: Checks GitHub Releases automatically on every launch (configurable in **Settings**) and shows a bottom-right update notification with localized EN / ZH-CN changelog notes. Downloads the release archive, verifies its SHA-256 checksum against `SHA256SUMS.txt`, extracts in place while preserving user config, shader/pipeline caches, and optional runtimes, syncs `hustler_game.dll`, and relaunches Ditto.
- **Gallery lightbox fixes**: Replaced flickering single-image swaps with a dual-buffer crossfade, opaque dark backdrop, and non-overlapping 3-column `<` / `>` navigation layout with a `1 / N` photo counter.
- **Interaction polish & DPI layout fixes**: Added sliding active indicators on graphics presets and achievement filters, smooth hover/press transitions across buttons and setting rows, smooth OOBE-to-launcher handoff, clear button hierarchy (separating destructive actions like reset timer), and alignment fixes across all pages at 125% DPI.
- **Redesigned in-game achievement toast**: Compact dark toast card with tier-colored emblem badge (Bronze / Silver / Gold / Mythic), two-line title and description, and Gamerscore pill.

## What's New in v0.7.1

- **Photo Mode PNG capture fix**: Corrected `XAppCaptureTakeScreenshotResult` from 1028 bytes to the exact 252-byte Xbox GDK layout (`[u8; 250]` + `u16` flag), fixing stack corruption during shutter capture. Waits for the PNG write before returning, moves HDR10 PQ-to-sRGB conversion off the present thread onto the `pc-picture` worker, adds `R16G16B16A16_FLOAT` scRGB fallback, and captures before drawing F9/F10 overlays.
- **Legacy `render.pack` detection**: Checks the `HUSTLER2` header program count on **System** and recommends rebuilding legacy packs (< 35,000 programs) with `ditto_packer.exe` so shadow-tile barrier and atlas fixes apply and background block artifacts are resolved.
- **Zero-overhead idle screenshot check**: Adds an atomic pending flag before locking the capture queue each frame.

## What's New in v0.7.0

- **Local shader pack generation (`core\ditto_packer.exe`)**: Builds `render.pack` directly on your PC from your own game files (supports cancel/resume and automatic NVIDIA / AMD / Intel target flags), keeping the release archive free of game-derived shader binaries. Pipeline metadata ships compressed as `core\render.pipelines.gz` (~1.16 MB).
- **Urgent texture priority queue**: Promotes textures waited on by `views.bring(slot)` to the front of both CPU layout and GPU copy queues (`to_the_front` / `Files::first`) to reduce rapid camera-turn stalls without extra VRAM thrashing.
- **Dual joined mesh+pixel keys**: Supports both legacy `FORMS` hashes and Darner's `blake3(n)` numbered joined shader keys so locally generated packs resolve cleanly.
- **Automatic first-run build & manual rebuild**: First-run setup generates `hustler.exe` and `render.pack` when missing (with progress, cancel, and retry, skipping when already present), and **System** exposes shader pack status and manual rebuild controls.

## Key Capabilities

- **Resolution-safe graphics presets**: All four presets only update rendering quality settings and **never overwrite** output resolution, display mode, HDR, frame-rate cap, upscaler, DLSS preset, or Frame Generation choices.
- **Photo Mode PNG screenshots + Gallery**: Hooks `XAppCaptureTakeScreenshot` (`0x55D_E988`) to save full-resolution PNGs under `<data>/screenshots/` (VODKA-compatible naming), with a built-in **Gallery** for lightbox preview, copy, Explorer shortcut, delete confirmation, and VODKA/LMB photo import.
- **Offline Achievements + save sync**: Full 55-entry catalog (1000 G), quiet 60-second import window on save load, atomic storage, in-game unlock toast, and an **Achievements** tab with filters, search, spoiler toggle, and backup + reset.
- **First-run setup & import**: Automatically scans for game folders, existing Ditto configs, and VODKA/LMB installs, copies imported settings/saves/bindings into Ditto's own folder, and skips pipeline prompts when caches are already built.
- **Portable AVX2 + PGO & hardware detection**: Built with `+avx2,+fma,+bmi1,+bmi2` and PGO (no `target-cpu=native`), gates redundant `bilateral3` sky texture loads behind `!has_depth`, and accurately detects 16 GB RAM PCs (15.7-15.9 GB usable) for preset recommendations.

## Graphics Presets

| Preset | Target | Textures | Ray Reconstruction | Reflections | Shadows | Best for |
| --- | --- | --- | --- | --- | --- | --- |
| **Series S** | `series-s` | `1 level down` | Off | Medium | Low | 8 GB GPUs or lower memory usage |
| **Series X** | `series-x` | Full | On (`default`) | High | Medium | Balanced console look with Ray Reconstruction |
| **Series X Advanced** | `series-x` | Full | On (`bilateral3`) | Ultra + Raw + Full | Low sun/local/RT, Medium soft | High reflection clarity with lighter shadows |
| **PS5 Pro** | `series-x` | Full | On (`default`) | Ultra + Raw + Full | High sun/local/soft, Ultra RT local | Higher shadow, volumetric, character, and vehicle detail (VRS off) |

## Optional Runtime Folders

Place only the optional third-party libraries you want beside `hustler.exe` / `ditto-core.exe`:

| Folder | Contents | Feature |
| --- | --- | --- |
| `dlss\` | `nvngx_dlss.dll`, `nvngx_dlssd.dll` | DLSS Super Resolution and Ray Reconstruction |
| `dlssnr\` | `nvngx_dlssnr.dll` | DLSS 5 Neural Rendering (experimental) |
| `streamline\` | `sl.interposer.dll` and Streamline plugins | DLSS Frame Generation and NVIDIA Reflex |
| `fsr\` | `amd_fidelityfx_loader_dx12.dll` + `amd_fidelityfx_upscaler_dx12.dll` (or `amd_fidelityfx_dx12.dll`) | AMD FSR upscaling |
| `xess\` | `libxess_fg.dll`, `libxell.dll` | Intel XeSS Frame Generation |
| `reshade\` | `ReShade64.dll` (or `dxgi.dll` beside the executable) | ReShade post-processing |
| `mods\` | `.asi`, `.dll` (and `ViceHook.dll` if used) | Native mods (on by default) |

## Key Runtime Features

- **Upscaling & Neural Rendering**: NVIDIA DLSS SR (presets A to O), AMD FSR, optional DLSS 5 Neural Rendering, and CAS/RCAS sharpening.
- **Ray Tracing & Reflections**: DLSS Ray Reconstruction (auto Preset F on driver 580+ with `bilateral3` hit-distance filtering), `raw_reflections`, `full_reflections`, and live `rt_reflections` tuning.
- **Frame Generation**: NVIDIA Streamline (2x to 4x) and Intel XeSS Frame Generation paired with NVIDIA Reflex and HUD-less separation.
- **ReBAR-off fallback**: Falls back automatically to `D3D12_HEAP_TYPE_CUSTOM` (`WRITE_COMBINE`, `L0`) when `GPUUploadHeapSupported` is unavailable (slower over PCIe; enable Resizable BAR in BIOS for best speed).
- **Ultrawide, 16:10, HDR10, and cutscene bars**: Native wide/tall aspect ratios, automatic UI scaling, BT.2020 PQ HDR10 output, and live `cutscene_bars` toggle.
- **Controllers & audio**: `bindings.ini` remapping, DualSense adaptive triggers, lightbar, touchpad, controller speaker routing (USB and Bluetooth Opus), and Bluetooth 3 kHz haptics.
- **Mods & ReShade**: Native `.asi`/`.dll` mod loading (with ViceHook delegation) and early ReShade loading (`LARP_RESHADE=0` to disable).
- **CPU & memory tuning**: Vectorized AVX2/AVX-512 software occlusion (`LARP_OCCLUSION_OPT=1`), RAM-aware pipeline retention (`2048` on 8 GB, `3584` on 16 GB, higher on 32/64 GB), and DirectStorage scheduling patches.

## Portable Mode & Data Safety

- Interface settings (`ditto-config.json`, `ditto-window.json`, `playtime.json`, `mod-profiles.json`) live in `%APPDATA%\Ditto`. Create an empty `ditto-portable.txt` beside `Ditto.exe` to store everything inside that folder instead.
- Before modifying an existing `settings.ini` for the first time, Ditto backs it up as `settings.ini.ditto.bak`.

## Credits & References

Ditto builds on and borrows ideas or patches from these projects and contributors:

- [Hustler by CoinToss](https://github.com/codyrainy-bit/hustler-by-cointoss) (base Hustler d137 runtime and build layout)
- [VODKA](https://github.com/skuza-oss/vodka) ([mirror](https://git.gtahub.st/skuza/vodka)) (raw/full reflection design, Photo Mode capture convention, PS5 Pro preset reference, launcher workflow, and VRAM estimation ideas)
- [larp-more-better (LMB)](https://github.com/larp-more-better/larp-more-better) (`rtultra` live RT reflection tuning, offline achievement schema, and preset references)
- [Darner](https://git.gtahub.st/TrustNo1/Darner) (`darner-archive`, `darner-shader`, `darner-pack`, and `shaders/replace` local `render.pack` builder, `mouselook`, `menumouse`, `mnk`, `vi_patch`, prompt font hooks, BCPack parity tests, PGO helpers, `cvv`, `shapes`, `cutscene_bars`, `fsr`, `speaker`, Bluetooth haptics, Windows Developer Mode shader cache keep-on, `reflection_tiles` fix, and present lock timing)
- [Nerr](https://git.gtahub.st/Nerr/larp-nerr) (urgent texture priority queue `to_the_front` / `Files::first`, slot-masked `Run` descriptor cache, single `Create*View` + copy, `pieces::committed` fast path, even frame pacing after late frames, and NVIDIA DRS Resizable BAR auto-enable)
- [Fidelity Hustler](https://github.com/808squigg/Fidelity) (via Nerr: RT address collision reservation `numbers.rs`, `rt_room` BVH budget patch gated to 16 GB+ GPUs, `unheld` view-item hang guard, AMD glass prepass skip, RAM-capped pipeline compilation threads, `Tex::refused()`, and faster device-removed reporting)
- [dualsense-ps5-parity](https://github.com/Chris346logo/dualsense-ps5-parity) by Chris346logo (DualSense speaker mix-group design)
- [jaxe](https://github.com/MrEikka/jaxe) by MrEikka (Intel XeSS Frame Generation swap-chain reference)
- [VI-Patch](https://github.com/ZiZc3/VI-Patch) by ZiZc3 (screen-edge patch)
- [Larp-Universal-Rain-Fix](https://github.com/KetcappDev/Larp-Universal-Rain-Fix) (MIT, rain fix reference)
- [larp-weather-fix](https://github.com/sov87/larp-weather-fix) (weather fix reference)
- [MFG-Unlocker](https://github.com/dashdogy/MFG-Unlocker) (DLSS Frame Generation support reference on RTX 20/30/40)
- [VI-Ultrawide](https://github.com/outcome/VI-Ultrawide) (ultrawide aspect and HUD layout reference)

## Building from Source

### Core runtime (Rust)

Requires Rust 1.98.1 (pinned by `rust-toolchain.toml`) and Visual Studio C++ Build Tools.

```powershell
cargo check --locked -p hustler-game
cargo build --release --locked -p hustler-game --lib
cargo build --release --locked -p hustler-game --bin hustler
cargo build --release --locked -p darner-pack --bin ditto_packer
```

For portable AVX2 builds, pass `-Ctarget-feature=+avx2,+fma,+bmi1,+bmi2`.

### Desktop interface (.NET 8 / WinUI 3)

Requires Windows 10 (build 19041+) or Windows 11 x64 and the .NET 8 SDK. Visual Studio is not required.

```powershell
dotnet test launcher\tests\Ditto.Core.Tests\Ditto.Core.Tests.csproj -c Release -p:Platform=x64
dotnet publish launcher\src\Ditto.App\Ditto.App.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained false
```

## License

GPL-3.0-or-later. See [LICENSE](LICENSE).
