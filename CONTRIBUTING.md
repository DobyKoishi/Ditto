# Contributing to Ditto (`ditto-dev`)

Thank you for contributing. Read [AGENTS.md](AGENTS.md) before opening a pull request; it lists the repository layout, hard invariants, and required checks.

## Workflow

1. Create a branch off `main` in `DobyKoishi/ditto-dev`.
2. Keep PRs focused and small (one bug fix, test, or optimization per PR).
3. Ensure the headless checks in `.github/workflows/ci.yml` pass:
   - `dotnet test launcher/tests/Ditto.Core.Tests/Ditto.Core.Tests.csproj -c Release -v minimal`
   - `dotnet build launcher/src/Ditto.App/Ditto.App.csproj -c Release -r win-x64 --self-contained true -v minimal`
   - `cargo test -p larp-game --lib`
   - Targeted `hustler-pc` unit tests (`panels::tests`, `engine::budget::tests`, `engine::shapes::tests`, `dlss::ngx::tests::rr_preset_gates_f_on_driver_580`)
4. Do not commit game assets, shader caches, proprietary SDK DLLs, or local configs/logs.
5. After review and merge into `ditto-dev`, maintainers run local PGO builds, in-game benchmarks, and 125% DPI UI verification before publishing a snapshot release to `DobyKoishi/Ditto`.

## Notes for Automated Optimization PRs (e.g. Stitch Loop)

Good candidates for automated PRs:
- Security and robustness hardening (updater Zip-Slip / SHA-256 edge cases, INI parsing, path validation).
- Allocation, locking, or I/O reductions backed by clear reasoning and unit tests.
- Localization parity fixes and regression tests for reported issues.

Changes affecting rendering pipelines, frame pacing, DLSS/RR hooks, or WinUI layouts should call out in the PR description that local GPU / 125% DPI verification is required before merging.
