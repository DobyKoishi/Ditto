[CmdletBinding()]
param(
    [int]$Pr = 0,
    [switch]$Rollback,
    [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$CargoTargetDir = "D:\Cache\cargo-target-pub",
    [string]$PgoProfData = "D:\Cache\pgo\hustler.profdata",
    [string]$GameBinDir = "D:\Games\GTA VI\hustler-by-cointoss\bin",
    [string]$PublishDir = "D:\Games\GTA VI\Ditto-local-test"
)

$ErrorActionPreference = "Stop"

function Invoke-External {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Exe,
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,
        [Parameter(Mandatory = $true)]
        [string]$StepName
    )

    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$StepName failed with exit code $LASTEXITCODE."
    }
}

$gameDllPath = Join-Path $GameBinDir "hustler_game.dll"
$backupDllPath = Join-Path $GameBinDir "hustler_game.dll.bak_last"

if ($Rollback -and $PSBoundParameters.ContainsKey("Pr")) {
    throw "Cannot combine -Rollback with -Pr."
}

if ($PSBoundParameters.ContainsKey("Pr") -and $Pr -le 0) {
    throw "Parameter -Pr must be a positive pull request number (got: $Pr)."
}

# Rollback mode: restore hustler_game.dll.bak_last only (no git sync, build, or launch).
if ($Rollback) {
    if (-not (Test-Path -LiteralPath $GameBinDir)) {
        throw "Game bin directory not found: $GameBinDir"
    }
    if (-not (Test-Path -LiteralPath $backupDllPath)) {
        throw "Rollback backup not found: $backupDllPath"
    }

    Write-Host "[Rollback] Restoring $backupDllPath -> $gameDllPath ..."
    Copy-Item -LiteralPath $backupDllPath -Destination $gameDllPath -Force
    Write-Host "Rollback complete."
    return
}

$manifestPath = Join-Path $RepoRoot "Cargo.toml"
$appProj = Join-Path $RepoRoot "launcher\src\Ditto.App\Ditto.App.csproj"

# 1. Git sync (main by default, or PR head when -Pr is provided).
if ($Pr -gt 0) {
    $prBranch = "pr-$Pr"
    Write-Host "[1/4] Fetching and checking out PR #$Pr ($prBranch)..."
    $currentBranchRaw = & git -C $RepoRoot rev-parse --abbrev-ref HEAD
    if ($LASTEXITCODE -ne 0) {
        throw "git rev-parse failed with exit code $LASTEXITCODE."
    }
    $currentBranch = ("$currentBranchRaw").Trim()
    if ($currentBranch -eq $prBranch) {
        Invoke-External -Exe "git" -Arguments @("-C", $RepoRoot, "checkout", "--detach", "HEAD") -StepName "git checkout --detach"
    }
    Invoke-External -Exe "git" -Arguments @("-C", $RepoRoot, "fetch", "--force", "origin", "pull/$Pr/head:$prBranch") -StepName "git fetch PR #$Pr"
    Invoke-External -Exe "git" -Arguments @("-C", $RepoRoot, "checkout", $prBranch) -StepName "git checkout $prBranch"
} else {
    Write-Host "[1/4] Syncing main branch (ff-only)..."
    Invoke-External -Exe "git" -Arguments @("-C", $RepoRoot, "checkout", "main") -StepName "git checkout main"
    Invoke-External -Exe "git" -Arguments @("-C", $RepoRoot, "pull", "--ff-only", "origin", "main") -StepName "git pull --ff-only origin main"
}

# 2. Build portable AVX2 + PGO hustler_game.dll.
if (-not (Test-Path -LiteralPath $PgoProfData)) {
    throw "PGO profile not found at '$PgoProfData'. Generate or provide a valid hustler.profdata before building."
}
if (-not (Test-Path -LiteralPath $GameBinDir)) {
    throw "Game bin directory not found: $GameBinDir"
}

Write-Host "[2/4] Building portable AVX2 + PGO hustler_game.dll..."
$prevRustFlags = $env:RUSTFLAGS
$prevEncodedRustFlags = $env:CARGO_ENCODED_RUSTFLAGS
try {
    $env:RUSTFLAGS = $null
    $sep = [char]0x1f
    $dllFlags = @(
        "-Ctarget-feature=+avx2,+fma,+bmi1,+bmi2",
        "-Cprofile-use=$PgoProfData"
    )
    $env:CARGO_ENCODED_RUSTFLAGS = $dllFlags -join $sep

    Invoke-External -Exe "cargo" -Arguments @(
        "build",
        "--manifest-path", $manifestPath,
        "--release",
        "-p", "hustler-game",
        "--lib",
        "--target-dir", $CargoTargetDir
    ) -StepName "cargo build hustler_game.dll"
} finally {
    $env:RUSTFLAGS = $prevRustFlags
    $env:CARGO_ENCODED_RUSTFLAGS = $prevEncodedRustFlags
}

$builtDllPath = Join-Path $CargoTargetDir "release\hustler_game.dll"
if (-not (Test-Path -LiteralPath $builtDllPath)) {
    throw "Built DLL not found at expected path: $builtDllPath"
}

# Back up existing hustler_game.dll to .bak_last before deploying the new build.
if (Test-Path -LiteralPath $gameDllPath) {
    Write-Host "  Backing up existing DLL -> $backupDllPath"
    Copy-Item -LiteralPath $gameDllPath -Destination $backupDllPath -Force
}
Write-Host "  Deploying $builtDllPath -> $gameDllPath"
Copy-Item -LiteralPath $builtDllPath -Destination $gameDllPath -Force

# 3. Publish Ditto.App (self-contained win-x64).
Write-Host "[3/4] Publishing Ditto.App to $PublishDir ..."
Invoke-External -Exe "dotnet" -Arguments @(
    "publish",
    $appProj,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-o", $PublishDir,
    "-v", "minimal"
) -StepName "dotnet publish Ditto.App"

$dittoExe = Join-Path $PublishDir "Ditto.exe"
$resourcesPri = Join-Path $PublishDir "resources.pri"
if (-not (Test-Path -LiteralPath $resourcesPri)) {
    throw "Missing resources.pri in publish output: $PublishDir"
}
if (-not (Test-Path -LiteralPath $dittoExe)) {
    throw "Missing Ditto.exe in publish output: $PublishDir"
}

# 4. Launch Ditto.exe.
Write-Host "[4/4] Launching $dittoExe ..."
Start-Process -FilePath $dittoExe -WorkingDirectory $PublishDir
Write-Host "Done."
