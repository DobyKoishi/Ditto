[CmdletBinding()]
param(
    [string]$Version = "0.7.3-win-x64",
    [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$CargoTargetDir = "",
    [string]$OutRoot = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string]$RefBinDir = "",
    [string]$BindingsSource = "",
    [string]$PgoProfData = "",
    [switch]$SkipRustBuild,
    [switch]$SkipDotnetPublish
)

if ([string]::IsNullOrWhiteSpace($CargoTargetDir)) {
    $CargoTargetDir = Join-Path $RepoRoot "target"
}

$ErrorActionPreference = "Stop"

$stageName = "Ditto-v$Version"
$stageDir = Join-Path $OutRoot $stageName
$zipPath = Join-Path $OutRoot "$stageName.zip"
$shaPath = Join-Path $OutRoot "$stageName.SHA256SUMS.txt"
$manifestPath = Join-Path $RepoRoot "Cargo.toml"
$appProj = Join-Path $RepoRoot "launcher\src\Ditto.App\Ditto.App.csproj"

if (-not $SkipRustBuild) {
    Write-Host "[1/5] Building portable AVX2 ditto_packer.exe and hustler_builder.exe..."
    $env:RUSTFLAGS = $null
    $sep = [char]0x1f
    $baseFlags = @(
        "-Ctarget-feature=+avx2,+fma,+bmi1,+bmi2",
        "--remap-path-prefix=$RepoRoot=.",
        "--remap-path-prefix=$env:USERPROFILE\.cargo=.cargo"
    )
    $env:CARGO_ENCODED_RUSTFLAGS = $baseFlags -join $sep
    cargo build --manifest-path $manifestPath --release -p darner-pack --bin ditto_packer --target-dir $CargoTargetDir
    if ($LASTEXITCODE -ne 0) { throw "ditto_packer build failed ($LASTEXITCODE)" }

    cargo build --manifest-path $manifestPath --release -p hustler-game --bin hustler --target-dir $CargoTargetDir
    if ($LASTEXITCODE -ne 0) { throw "hustler_builder build failed ($LASTEXITCODE)" }

    Write-Host "[2/5] Building portable AVX2 + PGO hustler_game.dll..."
    $dllFlags = $baseFlags
    if (Test-Path $PgoProfData) {
        $dllFlags += "-Cprofile-use=$PgoProfData"
    } else {
        Write-Warning "PGO profile not found at $PgoProfData; building without PGO."
    }
    $env:CARGO_ENCODED_RUSTFLAGS = $dllFlags -join $sep
    cargo build --manifest-path $manifestPath --release -p hustler-game --lib --target-dir $CargoTargetDir
    if ($LASTEXITCODE -ne 0) { throw "hustler_game.dll build failed ($LASTEXITCODE)" }
} else {
    Write-Host "[1-2/5] Skipping Rust builds (-SkipRustBuild)."
}

$publishDir = Join-Path $CargoTargetDir "ditto-app-publish"
if (-not $SkipDotnetPublish) {
    Write-Host "[3/5] Publishing WinUI 3 Ditto.App (self-contained win-x64)..."
    if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
    $legacyPublishDir = Join-Path $RepoRoot "launcher\src\Ditto.App\bin\Release\net8.0-windows10.0.22621.0\win-x64\publish"
    if (Test-Path $legacyPublishDir) { Remove-Item -Recurse -Force $legacyPublishDir }
    dotnet publish $appProj -c Release -r win-x64 --self-contained true -o $publishDir -v minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
} else {
    Write-Host "[3/5] Skipping dotnet publish (-SkipDotnetPublish)."
}

if (-not (Test-Path (Join-Path $publishDir "resources.pri"))) {
    throw "Missing resources.pri in publish output: $publishDir"
}

Write-Host "[4/5] Staging $stageDir ..."
if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
New-Item -ItemType Directory -Force $stageDir | Out-Null
$coreDir = Join-Path $stageDir "core"
$d3d12Dir = Join-Path $coreDir "D3D12"
New-Item -ItemType Directory -Force $d3d12Dir | Out-Null

# Copy published WinUI 3 app
Copy-Item -Recurse -Force (Join-Path $publishDir "*") $stageDir

# Copy core binaries
$gameDllSrc = Join-Path $CargoTargetDir "release\hustler_game.dll"
$builderSrc = Join-Path $CargoTargetDir "release\hustler.exe"
$packerSrc = Join-Path $CargoTargetDir "release\ditto_packer.exe"
$d3d12Src = Join-Path $RefBinDir "D3D12\D3D12Core.dll"
$pipelinesSrc = Join-Path $RefBinDir "render.pipelines"

foreach ($req in @($gameDllSrc, $builderSrc, $packerSrc, $d3d12Src)) {
    if (-not (Test-Path $req)) { throw "Required binary missing: $req" }
}

Copy-Item -Force $gameDllSrc (Join-Path $coreDir "hustler_game.dll")
Copy-Item -Force $builderSrc (Join-Path $coreDir "hustler_builder.exe")
Copy-Item -Force $packerSrc (Join-Path $coreDir "ditto_packer.exe")
Copy-Item -Force $d3d12Src (Join-Path $d3d12Dir "D3D12Core.dll")

$sdkLayersSrc = Join-Path $RefBinDir "D3D12\d3d12SDKLayers.dll"
if (Test-Path $sdkLayersSrc) {
    Copy-Item -Force $sdkLayersSrc (Join-Path $d3d12Dir "d3d12SDKLayers.dll")
}

if (Test-Path $BindingsSource) {
    Copy-Item -Force $BindingsSource (Join-Path $coreDir "bindings.ini")
}

# Compress render.pipelines metadata only (no game-derived shaders)
if (Test-Path $pipelinesSrc) {
    $gzDst = Join-Path $coreDir "render.pipelines.gz"
    $inFs = [IO.File]::OpenRead($pipelinesSrc)
    $outFs = [IO.File]::Create($gzDst)
    $gz = [IO.Compression.GZipStream]::new($outFs, [IO.Compression.CompressionLevel]::Optimal, $false)
    try {
        $inFs.CopyTo($gz)
    } finally {
        $gz.Dispose()
        $outFs.Dispose()
        $inFs.Dispose()
    }
    $gzMb = (Get-Item $gzDst).Length / 1MB
    Write-Host ("  Compressed render.pipelines -> render.pipelines.gz ({0:N2} MB)" -f $gzMb)
} else {
    Write-Warning "Reference render.pipelines not found at $pipelinesSrc; skipping .gz seed."
}

# Strict deny-list check before archiving
$forbiddenPatterns = @(
    "render.pack",
    "render.raw.pack",
    "hustler.exe",
    "nvngx_dlss*.dll",
    "sl.*.dll",
    "amd_fidelityfx*.dll",
    "libxess*.dll",
    "*.log",
    "*.sav"
)
$violations = @()
$allStaged = Get-ChildItem -Recurse -File $stageDir
foreach ($f in $allStaged) {
    foreach ($pat in $forbiddenPatterns) {
        if ($f.Name -like $pat) {
            $violations += $f.FullName
        }
    }
}
if ($violations.Count -gt 0) {
    throw "Deny-list violation(s) found in staged package:`n$($violations -join "`n")"
}

# Verify no unexpected xbf/pri loss
if (-not (Test-Path (Join-Path $stageDir "Ditto.exe"))) { throw "Ditto.exe missing from stage." }
if (-not (Test-Path (Join-Path $stageDir "resources.pri"))) { throw "resources.pri missing from stage." }

Write-Host "[5/5] Creating local zip and SHA256SUMS..."
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

$stageBytes = ($allStaged | Measure-Object -Property Length -Sum).Sum
$zipBytes = (Get-Item $zipPath).Length

$zipHash = (Get-FileHash -Algorithm SHA256 $zipPath).Hash.ToLowerInvariant()
$dllHash = (Get-FileHash -Algorithm SHA256 (Join-Path $coreDir "hustler_game.dll")).Hash.ToLowerInvariant()
$builderHash = (Get-FileHash -Algorithm SHA256 (Join-Path $coreDir "hustler_builder.exe")).Hash.ToLowerInvariant()
$packerHash = (Get-FileHash -Algorithm SHA256 (Join-Path $coreDir "ditto_packer.exe")).Hash.ToLowerInvariant()

$sums = @(
    "$zipHash  $stageName.zip",
    "$dllHash  core/hustler_game.dll",
    "$builderHash  core/hustler_builder.exe",
    "$packerHash  core/ditto_packer.exe"
)
[IO.File]::WriteAllLines($shaPath, $sums, [Text.UTF8Encoding]::new($false))

Write-Host ("DONE (local only):")
Write-Host ("  Folder : {0} ({1:N2} MB, {2} files)" -f $stageDir, ($stageBytes / 1MB), $allStaged.Count)
Write-Host ("  Zip    : {0} ({1:N2} MB)" -f $zipPath, ($zipBytes / 1MB))
Write-Host ("  SHA256 : {0}" -f $shaPath)
