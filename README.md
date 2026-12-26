<p align="center">
  <img src="launcher/src/Ditto.App/Assets/DittoIcon.png" alt="Ditto" width="112" height="112" />
</p>

<h1 align="center">Ditto</h1>

<p align="center">
  A tuned Windows x64 Xbox Series compatibility layer with a native WinUI 3 desktop interface.
  <br />
  <strong>v0.8.0</strong> · Windows 10/11 x64 · GPL-3.0-or-later · <a href="README.zh-CN.md">简体中文</a>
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

## Benchmarks (Long-Session Gameplay)

Measured on Windows 11 x64 with **AMD Ryzen 5 5600X**, **16 GB RAM**, **NVIDIA GeForce RTX 4070 SUPER (12 GB)**, Driver **621.47**.

Settings across runs: `2560x1440` borderless HDR, `DLSS Quality` (internal `1712x960`), `Ray Reconstruction` ON (`Preset F`, `bilateral3`), `Raw Reflections` ON, `Full Reflections` ON, Streamline `2x Frame Generation`.

| Milestone (20-25 min free-roam runs) | Avg / Median Frame Time | Approx. Raw / 2x FG FPS | CPU Recording Median | Stability |
| :--- | :---: | :---: | :---: | :--- |
| **Pre-0.8 baseline (single graphics queue)** | `30.3 - 34.8 ms` | `~29-33 / 58-66 fps` | `24.7 - 26.4 ms` | Worst spike `74.4 ms` |
| **CPU recording optimizations** | `30.37 / 29.8 ms` | `32.9 / 66 fps` | `13.5 - 16.0 ms` | Steady-state worst spike `51.8 - 52.6 ms` |
| **+ 4-queue D3D12 Async Compute** | `28.07 / 27.6 ms` | `35.6 / 71 fps` | `13.7 - 16.2 ms` | 53,400 frames, 0 panics |
| **v0.8.0 (+ DXIL shader pack rebuild)** | **`25.23 / 24.5 ms`** | **`39.6 / 79 fps`** | `19.9 - 22.5 ms` | 59,100 frames, 0 panics, 0 refused pipelines |

> **Why portable AVX2 + PGO matters:** Building `hustler_game.dll` with PGO and portable `+avx2,+fma,+bmi1,+bmi2` flags recovers roughly **+4 to +5 fps** compared to non-PGO release builds while staying compatible across modern x86-64 CPUs (no `target-cpu=native`).

## Download & Quick Start

1. Download **`Ditto-v0.8.0-win-x64.zip`** from the [Releases](https://github.com/DobyKoishi/Ditto/releases/latest) page (verify with `SHA256SUMS.txt` if desired).
2. Extract to a folder outside `Program Files` (for example `D:\Ditto\`).
3. Ensure the [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0) is installed. Windows App Runtime is already bundled with the app.
4. Open `Ditto.exe`:
   - On first launch, the setup flow automatically detects nearby game folders (`game_scarlett_master.exe`), runtime binaries (`hustler.exe` or `ditto-core.exe`), and existing **Ditto**, **VODKA**, or **LMB** installs.
   - If you import from VODKA or LMB, Ditto copies settings, saves, and bindings into its own folder without modifying your original setup.
   - The included `core\` folder contains portable AVX2 + PGO **`hustler_game.dll`**, **`hustler_builder.exe`**, **`ditto_packer.exe`**, **`D3D12\D3D12Core.dll`**, **`bindings.ini`**, and compressed **`render.pipelines.gz`** metadata (~1.16 MB, zero game-derived shader binaries).
   - On first run (or via **System -> Build shader pack**), Ditto extracts `render.pipelines`, builds **`hustler.exe`** from your `game_scarlett_master.exe`, and compiles **`render.pack`** locally from your own game files with **`ditto_packer.exe`** (resumable if cancelled; auto-selects NVIDIA, AMD, or Intel target flags).
   - If you already have `hustler-by-cointoss\bin\`, drop `core\hustler_game.dll` into it (back up the original first), rebuild `render.pack` via **System -> Build shader pack** when upgrading to v0.8.0, and point Ditto Settings to `bin\hustler.exe`.
5. Pick a graphics preset on **Home**, complete the one-time **Compile pipelines** step (recommended before your first session and after GPU driver updates), and click **Play**.

While playing:
- **F9**: performance overlay
- **F10**: in-game settings menu

## What's New in v0.8.0

See [CHANGELOG.md](CHANGELOG.md) for the full release history since `v0.7.0`.

- **Higher frame rate & 4-queue D3D12 Async Compute**: Offloads compute and ray-tracing structure work across 4 async compute queues and optimizes CPU command recording, PSO pre-warming, and frame memory allocation.
- **Faster GPU shaders (`render.pack` rebuild required)**: Adds new DXIL shader optimization passes plus raw reflection and water ray-cycle rules. Upgrading users should rebuild `render.pack` via **System -> Build shader pack** (or `ditto_packer.exe`).
- **Sharper DLSS Ray Reconstruction reflections**: Activates frame-1 raw trace hit-distance capture, Specular Motion Vectors to cut reflection ghosting while turning the camera, roughness broadening, and wet-surface coat handling.
- **Stability, display & upscaler fixes**: Adds lasting culling pipelines, redundant stencil-twin copy elision, shader-compile memory guards, mission-script null-object protection (plus opt-in `DARNER_INDIRECT_CLAMP=1` for troubleshooting), 16:10/ultrawide borderless black-bar aspect preservation, XeSS FG fixes, and D3D12 Enhanced Barriers for optional DLSS 5 Neural Rendering.
- **Launcher & self-updater hardening**: Strict SHA-256 verification and Zip-Slip safe archive extraction, concurrency-safe `play.log` and offline achievement saves, and clean recursive save backup restore.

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

- **Upscaling & Neural Rendering**: NVIDIA DLSS SR (presets `M`, `L`, `K`, `J`, `E`), AMD FSR, optional DLSS 5 Neural Rendering (with D3D12 Enhanced Barriers), and CAS/RCAS sharpening.
- **Ray Tracing & Reflections**: Complete DLSS Ray Reconstruction (`u4` Specular Motion Vectors, frame-1 unified `R16G16_FLOAT` raw trace hit-distance capture, `RR_TOKSVIG` roughness broadening, `ORDERED_WET` coat handling, auto Preset F on driver 580+ with `bilateral3` hit-distance filtering), `raw_reflections`, `full_reflections`, and live `rt_reflections` tuning.
- **Frame Generation**: NVIDIA Streamline (2x to 4x) and Intel XeSS Frame Generation paired with NVIDIA Reflex and HUD-less separation.
- **ReBAR-off fallback**: Falls back automatically to `D3D12_HEAP_TYPE_CUSTOM` (`WRITE_COMBINE`, `L0`) when `GPUUploadHeapSupported` is unavailable (slower over PCIe; enable Resizable BAR in BIOS for best speed).
- **Ultrawide, 16:10, HDR10, and cutscene bars**: Native wide/tall aspect ratios with borderless letterbox/pillarbox aspect preservation, automatic UI scaling, BT.2020 PQ HDR10 output, and live `cutscene_bars` toggle.
- **Controllers & audio**: `bindings.ini` remapping, DualSense adaptive triggers, lightbar, touchpad, controller speaker routing (USB and Bluetooth Opus), and Bluetooth 3 kHz haptics.
- **Mods & ReShade**: Native `.asi`/`.dll` mod loading (with ViceHook delegation) and early ReShade loading (`LARP_RESHADE=0` to disable).
- **CPU, async compute & memory tuning**: 4-queue D3D12 Async Compute routing, CPU command recording optimizations (100% graphics PSO pre-warming, O(1) binned frame allocator, async spare texture heap replenishment), vectorized AVX2/AVX-512 software occlusion (`LARP_OCCLUSION_OPT=1`), RAM-aware pipeline retention, and DirectStorage scheduling patches.

## Portable Mode & Data Safety

- Interface settings (`ditto-config.json`, `ditto-window.json`, `playtime.json`, `mod-profiles.json`) live in `%APPDATA%\Ditto`. Create an empty `ditto-portable.txt` beside `Ditto.exe` to store everything inside that folder instead.
- Before modifying an existing `settings.ini` for the first time, Ditto backs it up as `settings.ini.ditto.bak`.

## Credits & References

Ditto builds on and borrows ideas or patches from these projects and contributors:

- [Hustler by CoinToss](https://github.com/codyrainy-bit/hustler-by-cointoss) (base Hustler d137 runtime and build layout)
- VODKA (raw/full reflection design, Photo Mode capture convention, PS5 Pro preset reference, launcher workflow, and VRAM estimation ideas)
- [larp-more-better (LMB)](https://github.com/larp-more-better/larp-more-better) (`rtultra` live RT reflection tuning, offline achievement schema, and preset references)
- [Darner](https://git.gtahub.st/TrustNo1/Darner) (`darner-archive`, `darner-shader`, `darner-pack`, and `shaders/replace` local `render.pack` builder, `mouselook`, `menumouse`, `mnk`, `vi_patch`, prompt font hooks, BCPack parity tests, PGO helpers, `cvv`, `shapes`, `cutscene_bars`, `fsr`, `speaker`, Bluetooth haptics, Windows Developer Mode shader cache keep-on, `reflection_tiles` fix, present lock timing, and stability/bandwidth suite)
- [Nerr](https://git.gtahub.st/Nerr/larp-nerr) (urgent texture priority queue `to_the_front` / `Files::first`, slot-masked `Run` descriptor cache, single `Create*View` + copy, `pieces::committed` fast path, even frame pacing after late frames, NVIDIA DRS Resizable BAR auto-enable, and raw reflection / water ray-cycle shader rules)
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
