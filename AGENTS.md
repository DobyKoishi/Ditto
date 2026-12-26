# AGENTS.md

Guidelines for automated agents (including Stitch Loop) and contributors working on **`DobyKoishi/ditto-dev`**.

## Repository Layout & Split

- **`DobyKoishi/ditto-dev`** (this repo): private development repository where PRs, CI checks, and iterative improvements land.
- **`DobyKoishi/Ditto`**: public release repository updated only via curated squashed snapshots and annotated tags from a verified local build. Never open automated PRs directly against `DobyKoishi/Ditto`.
- Key paths:
  - `launcher/src/Ditto.Core/`: .NET 8 core logic (settings catalog, formatter, presets, auto-config, VRAM estimator, updater, localization, save/achievement sync).
  - `launcher/src/Ditto.App/`: Native WinUI 3 desktop launcher (`Ditto.exe`).
  - `launcher/tests/Ditto.Core.Tests/`: xUnit tests for `Ditto.Core`.
  - `crates/larp-game/`: Game settings table (`src/settings.rs`), offsets, and hooks shared with the runtime.
  - `crates/hustler-pc/`: Windows x64 runtime core (D3D12, DLSS SR/RR, reflections, overlays, achievement toast, Photo Mode capture).
  - `scripts/package-local.ps1`: Local release packager (never commits generated artifacts).

## Hard Invariants (Do Not Break)

1. **No restricted or proprietary assets**: Never commit game files, `saves/`, `screenshots/`, `render.pack`, `hustler.exe`, uncompressed `render.pipelines`, `.pdb` scratch artifacts, credentials, or third-party SDK DLLs (DLSS, Streamline, FSR, XeSS, ReShade).
2. **Resolution-safe graphics presets**: Presets (`Series S`, `Series X`, `Series X Advanced`, `PS5 Pro`) in `PresetCatalog.cs` must **never** overwrite `resolution`, `display_mode`, `hdr`, `frame_rate`, `upscaler`, `upscaler_mode`, `dlss_preset`, or `frame_generation`.
3. **Resolution & preset parity**: Keep `ResolutionChoices` in `launcher/src/Ditto.Core/Services/SettingCatalog.cs` synced with `crates/larp-game/src/settings.rs` in strict descending `(width, height)` order. Keep `dlss_preset` focused on practical presets (`M`, `L`, `K`, `J`, `E`) and explain what `rr_preset = default` resolves to (Preset F on NVIDIA driver 580+, else E).
4. **Portable CPU target**: Runtime builds (`hustler_game.dll`, `hustler_builder.exe`, `ditto_packer.exe`) must use `-Ctarget-feature=+avx2,+fma,+bmi1,+bmi2`. Never use `target-cpu=native`.
5. **Updater safety**: `UpdateCheckService` must verify downloaded archive SHA-256 against `SHA256SUMS.txt` and preserve user config, shader/pipeline caches, and optional runtimes when applying updates. Guard archive extraction against Zip-Slip / path traversal.
6. **Localization & copy**: Every UI string key must exist in both `Strings.En.cs` and `Strings.ZhCn.cs`, with zero em dashes (`U+2014`). Keep `README.md` / `README.zh-CN.md` and release notes strictly feature-focused (zero control chars, zero UI-theme fluff).

## Verification Commands (CI / Headless)

Run these before opening or approving a PR:

```powershell
# Repository guardrails (localization key symmetry, zero U+2014, no target-cpu=native)
python3 .github/scripts/check_guardrails.py

# .NET unit tests (includes localization parity and updater checks)
dotnet test launcher/tests/Ditto.Core.Tests/Ditto.Core.Tests.csproj -c Release -v minimal

# WinUI 3 launcher build check
dotnet build launcher/src/Ditto.App/Ditto.App.csproj -c Release -r win-x64 --self-contained true -v minimal

# Rust headless unit tests (no GPU or game files required)
cargo test --lib -p darner-archive -p darner-pack -p hustler-input -p hustler-sound -p larp-core -p larp-deflate -p larp-game -p larp-loader -p larp-opus
cargo test -p darner-shader --lib -- --skip emit::buffer_tests:: --skip emit::lower::perm:: --skip emit::lower::rayquery:: --skip emit::rect::
cargo test -p larp-formats --lib -- --skip bcpack::parity::cache_identity_matches_the_reference
# Plus headless hustler-pc unit tests (see .github/workflows/ci.yml for the GPU/D3D12 --skip list)
```

## Local Human Gate Before Public Release

Automated PRs must stay human-reviewed. After merging into `ditto-dev`, a maintainer verifies locally before releasing to `DobyKoishi/Ditto`:

1. Rebuild `hustler_game.dll` with portable AVX2 + PGO profile (`D:\Cache\pgo\hustler.profdata` or equivalent) if any Rust crate changed.
2. Run in-game benchmark comparing native FPS, median frame time, `1% low`, and VRAM (no regressions).
3. Visually inspect changed WinUI pages at 125% DPI in both Dark/Light and EN/ZH-CN modes.
4. Package via `scripts/package-local.ps1`, verify deny-list and SHA-256 checksums, snapshot push to `DobyKoishi/Ditto`, and verify Release API read-back.
