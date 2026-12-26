using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ditto.Core.Services;

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    NoReleasePublished,
    Error
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseName,
    string? ReleaseNotes,
    string? ReleaseUrl,
    string? AssetName,
    string? AssetDownloadUrl,
    string? ErrorMessage,
    string? Sha256AssetDownloadUrl = null);

public sealed record UpdateInstallProgress(string Stage, double Percent);

public sealed record StagedUpdateResult(
    bool CanApplyInPlace,
    string? ScriptPath,
    string? ExtractedDir,
    string ZipPath);

public static class UpdateCheckService
{
    public const string CurrentVersion = "0.7.2";
    public const string DefaultRepoSlug = "DobyKoishi/Ditto";

    private static readonly HttpClient Http = CreateClient();

    public static int CompareVersions(string a, string b)
    {
        var (majA, minA, patA, preA) = ParseVersion(a);
        var (majB, minB, patB, preB) = ParseVersion(b);

        var cmp = majA.CompareTo(majB);
        if (cmp != 0) return cmp;
        cmp = minA.CompareTo(minB);
        if (cmp != 0) return cmp;
        cmp = patA.CompareTo(patB);
        if (cmp != 0) return cmp;

        // Release version (empty prerelease) ranks higher than prerelease tags.
        if (string.IsNullOrEmpty(preA) && !string.IsNullOrEmpty(preB)) return 1;
        if (!string.IsNullOrEmpty(preA) && string.IsNullOrEmpty(preB)) return -1;
        return string.Compare(preA, preB, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(
        string repoSlug = DefaultRepoSlug,
        CancellationToken ct = default)
    {
        var fallbackUrl = $"https://github.com/{repoSlug}/releases";
        try
        {
            var apiUrl = $"https://api.github.com/repos/{repoSlug}/releases/latest";
            using var resp = await Http.GetAsync(apiUrl, ct);

            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.NoReleasePublished,
                    CurrentVersion,
                    null,
                    null,
                    null,
                    fallbackUrl,
                    null,
                    null,
                    null);
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Error,
                    CurrentVersion,
                    null,
                    null,
                    null,
                    fallbackUrl,
                    null,
                    null,
                    $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
            var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
            var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() : null;
            var htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? fallbackUrl : fallbackUrl;

            string? assetName = null;
            string? assetUrl = null;
            string? sha256AssetUrl = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var aName = asset.TryGetProperty("name", out var an) ? an.GetString() ?? string.Empty : string.Empty;
                    var aUrl = asset.TryGetProperty("browser_download_url", out var au) ? au.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrEmpty(aUrl)) continue;
                    if (assetUrl is null && aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        assetName = aName;
                        assetUrl = aUrl;
                    }
                    else if (sha256AssetUrl is null &&
                             (string.Equals(aName, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
                              aName.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)))
                    {
                        sha256AssetUrl = aUrl;
                    }
                }
            }

            var hasUpdate = !string.IsNullOrWhiteSpace(tag) && CompareVersions(tag, CurrentVersion) > 0;
            return new UpdateCheckResult(
                hasUpdate ? UpdateCheckStatus.UpdateAvailable : UpdateCheckStatus.UpToDate,
                CurrentVersion,
                string.IsNullOrWhiteSpace(tag) ? CurrentVersion : tag,
                name,
                body,
                htmlUrl,
                assetName,
                assetUrl,
                null,
                sha256AssetUrl);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Error,
                CurrentVersion,
                null,
                null,
                null,
                fallbackUrl,
                null,
                null,
                ex.Message);
        }
    }

    public static string ExtractLocalizedChangelog(string? releaseNotes, bool isChinese)
    {
        if (string.IsNullOrWhiteSpace(releaseNotes)) return string.Empty;

        var normalized = releaseNotes.Replace("\r\n", "\n").Replace('\r', '\n');
        var splitMatch = Regex.Match(normalized, @"(?m)^\s*---\s*$|^\s*#{2,3}\s*更新内容");
        string section;
        if (splitMatch.Success)
        {
            var isZhHeadingFirst = splitMatch.Value.Contains("更新内容", StringComparison.Ordinal);
            if (isChinese)
            {
                section = normalized[splitMatch.Index..];
                section = Regex.Replace(section, @"^\s*---\s*\n?", string.Empty);
                section = Regex.Replace(section, @"^\s*#{2,3}\s*更新内容[^\n]*\n?", string.Empty);
            }
            else
            {
                section = isZhHeadingFirst ? normalized[..splitMatch.Index] : normalized[..splitMatch.Index];
            }
        }
        else
        {
            section = normalized;
        }

        if (string.IsNullOrWhiteSpace(section))
        {
            section = normalized;
        }

        return CleanMarkdownText(section);
    }

    private static string CleanMarkdownText(string markdown)
    {
        var lines = markdown.Split('\n');
        var outLines = new List<string>(lines.Length);
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (Regex.IsMatch(line, @"^\s*---\s*$")) continue;
            var heading = Regex.Match(line, @"^\s*#{1,6}\s+(.+)$");
            if (heading.Success)
            {
                line = heading.Groups[1].Value.Trim();
            }
            else if (Regex.IsMatch(line, @"^\s*-\s+"))
            {
                line = "• " + Regex.Replace(line, @"^\s*-\s+", string.Empty);
            }

            line = Regex.Replace(line, @"\*\*(.+?)\*\*", "$1");
            line = Regex.Replace(line, @"`([^`]+)`", "$1");
            line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]+\)", "$1");
            outLines.Add(line);
        }

        var joined = string.Join('\n', outLines);
        // Strip duplicate top-level "What's New" / "更新内容" heading since the popup displays its own label.
        joined = Regex.Replace(joined, @"(?im)^(?:what's new|更新内容)\s*\n+", string.Empty);
        joined = Regex.Replace(joined, @"(?im)\n+(?:what's new|更新内容)\s*\n+", "\n\n");
        joined = Regex.Replace(joined, @"\n{3,}", "\n\n").Trim();
        return joined;
    }

    public static string? ParseExpectedSha256(string sha256SumsContent, string assetFileName)
    {
        if (string.IsNullOrWhiteSpace(sha256SumsContent) || string.IsNullOrWhiteSpace(assetFileName))
        {
            return null;
        }

        var target = Path.GetFileName(assetFileName);
        foreach (var rawLine in sha256SumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            var match = Regex.Match(line, @"^([0-9a-fA-F]{64})\s+\*?(.+)$");
            if (!match.Success) continue;
            var hash = match.Groups[1].Value.ToLowerInvariant();
            var file = match.Groups[2].Value.Trim();
            if (string.Equals(file, target, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(file), target, StringComparison.OrdinalIgnoreCase))
            {
                return hash;
            }
        }
        return null;
    }

    public static async Task<StagedUpdateResult> DownloadAndStageUpdateAsync(
        UpdateCheckResult update,
        string installDir,
        string? externalRuntimeBinDir = null,
        IProgress<UpdateInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.AssetDownloadUrl))
        {
            throw new InvalidOperationException("No downloadable zip asset found in release.");
        }

        var safeVer = Regex.Replace(update.LatestVersion ?? "latest", @"[^a-zA-Z0-9._-]", "_");
        var stageDir = Path.Combine(Path.GetTempPath(), "DittoUpdate", safeVer);
        if (Directory.Exists(stageDir))
        {
            Directory.Delete(stageDir, recursive: true);
        }
        Directory.CreateDirectory(stageDir);

        var zipName = Path.GetFileName(string.IsNullOrWhiteSpace(update.AssetName) ? $"Ditto-{safeVer}.zip" : update.AssetName);
        var zipPath = Path.Combine(stageDir, zipName);
        var tmpPath = zipPath + ".tmp";

        progress?.Report(new UpdateInstallProgress("downloading", 0));
        try
        {
            using var resp = await Http.GetAsync(update.AssetDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength;

            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    received += read;
                    if (total is > 0)
                    {
                        progress?.Report(new UpdateInstallProgress("downloading", Math.Clamp((received / (double)total.Value) * 80.0, 0, 80)));
                    }
                }
            }
            File.Move(tmpPath, zipPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }

        if (!string.IsNullOrWhiteSpace(update.Sha256AssetDownloadUrl))
        {
            progress?.Report(new UpdateInstallProgress("verifying", 85));
            var sumsText = await Http.GetStringAsync(update.Sha256AssetDownloadUrl, ct);
            var expected = ParseExpectedSha256(sumsText, zipName);
            if (!string.IsNullOrWhiteSpace(expected))
            {
                await using var fs = File.OpenRead(zipPath);
                var actualBytes = await SHA256.HashDataAsync(fs, ct);
                var actual = Convert.ToHexString(actualBytes).ToLowerInvariant();
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"SHA-256 mismatch (expected {expected[..12]}..., got {actual[..12]}...).");
                }
            }
        }

        progress?.Report(new UpdateInstallProgress("extracting", 92));
        var extractedDir = Path.Combine(stageDir, "extracted");
        Directory.CreateDirectory(extractedDir);
        ZipFile.ExtractToDirectory(zipPath, extractedDir, overwriteFiles: true);

        if (!File.Exists(Path.Combine(extractedDir, "Ditto.exe")))
        {
            var nestedExe = Directory.EnumerateFiles(extractedDir, "Ditto.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (nestedExe is not null)
            {
                extractedDir = Path.GetDirectoryName(nestedExe) ?? extractedDir;
            }
            else
            {
                throw new InvalidDataException("Update archive does not contain Ditto.exe.");
            }
        }

        if (!IsDirectoryWritable(installDir))
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var downloadsDir = Path.Combine(userProfile, "Downloads");
            if (!Directory.Exists(downloadsDir)) downloadsDir = Path.GetTempPath();
            var fallbackZip = Path.Combine(downloadsDir, zipName);
            File.Copy(zipPath, fallbackZip, overwrite: true);
            progress?.Report(new UpdateInstallProgress("done", 100));
            return new StagedUpdateResult(false, null, null, fallbackZip);
        }

        var scriptPath = Path.Combine(stageDir, "apply-update.ps1");
        var scriptContent = BuildApplyUpdateScript(
            Environment.ProcessId,
            extractedDir,
            installDir,
            externalRuntimeBinDir,
            stageDir);
        await File.WriteAllTextAsync(scriptPath, scriptContent, new UTF8Encoding(false), ct);
        progress?.Report(new UpdateInstallProgress("applying", 100));
        return new StagedUpdateResult(true, scriptPath, extractedDir, zipPath);
    }

    public static string BuildApplyUpdateScript(
        int parentPid,
        string extractedDir,
        string installDir,
        string? externalRuntimeBinDir,
        string stageDir)
    {
        static string Esc(string? s) => (s ?? string.Empty).Replace("'", "''");

        return $@"$ErrorActionPreference = 'Stop'
$parentPid = {parentPid}
$src = '{Esc(extractedDir)}'
$dst = '{Esc(installDir)}'
$extBin = '{Esc(externalRuntimeBinDir)}'
$stage = '{Esc(stageDir)}'

$deadline = (Get-Date).AddSeconds(30)
while ((Get-Date) -lt $deadline) {{
    $p = Get-Process -Id $parentPid -ErrorAction SilentlyContinue
    if (-not $p) {{ break }}
    Start-Sleep -Milliseconds 250
}}
Start-Sleep -Milliseconds 400

$preserveExact = @(
    'ditto-portable.txt',
    'ditto-config.json',
    'ditto-window.json',
    'playtime.json',
    'mod-profiles.json',
    'core\render.pack',
    'core\render.pack.vendor',
    'core\render.pipelines',
    'core\hustler.exe',
    'core\game-dir.txt'
)
$preservePrefixes = @(
    'core\dlss\',
    'core\dlssnr\',
    'core\streamline\',
    'core\fsr\',
    'core\xess\',
    'core\reshade\',
    'core\mods\'
)

$srcNorm = $src.TrimEnd('\') + '\'
Get-ChildItem -LiteralPath $src -Recurse -File | ForEach-Object {{
    $rel = $_.FullName.Substring($srcNorm.Length)
    $relLower = $rel.ToLowerInvariant()
    if ($preserveExact -contains $relLower) {{ return }}
    foreach ($pref in $preservePrefixes) {{
        if ($relLower.StartsWith($pref)) {{ return }}
    }}
    $target = Join-Path $dst $rel
    $targetDir = Split-Path -Parent $target
    if (-not (Test-Path -LiteralPath $targetDir)) {{
        New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
    }}
    Copy-Item -LiteralPath $_.FullName -Destination $target -Force
}}

if (-not [string]::IsNullOrWhiteSpace($extBin) -and (Test-Path -LiteralPath $extBin)) {{
    $dstCore = (Join-Path $dst 'core').TrimEnd('\')
    $extNorm = $extBin.TrimEnd('\')
    if (-not [string]::Equals($dstCore, $extNorm, [StringComparison]::OrdinalIgnoreCase)) {{
        $runningGame = Get-Process -Name 'hustler' -ErrorAction SilentlyContinue
        if (-not $runningGame) {{
            $newDll = Join-Path $dstCore 'hustler_game.dll'
            $extDll = Join-Path $extNorm 'hustler_game.dll'
            if (Test-Path -LiteralPath $newDll) {{
                if (Test-Path -LiteralPath $extDll) {{
                    Copy-Item -LiteralPath $extDll -Destination ($extDll + '.bak_prev') -Force
                }}
                Copy-Item -LiteralPath $newDll -Destination $extDll -Force
            }}
            foreach ($helper in @('ditto_packer.exe', 'hustler_builder.exe')) {{
                $newH = Join-Path $dstCore $helper
                $extH = Join-Path $extNorm $helper
                if ((Test-Path -LiteralPath $newH) -and (Test-Path -LiteralPath $extH)) {{
                    Copy-Item -LiteralPath $newH -Destination $extH -Force
                }}
            }}
        }}
    }}
}}

$exe = Join-Path $dst 'Ditto.exe'
if (Test-Path -LiteralPath $exe) {{
    Start-Process -FilePath $exe -WorkingDirectory $dst
}}

Start-Sleep -Milliseconds 600
try {{ Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue }} catch {{}}
";
    }

    public static void LaunchApplyScript(string scriptPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        Process.Start(psi);
    }

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".ditto-write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<string> DownloadAssetAsync(
        string downloadUrl,
        string fileName,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloadsDir = Path.Combine(userProfile, "Downloads");
        if (!Directory.Exists(downloadsDir))
        {
            downloadsDir = Path.GetTempPath();
        }

        var safeName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "ditto-update.zip" : fileName);
        var destPath = Path.Combine(downloadsDir, safeName);
        var tmpPath = destPath + ".tmp";

        try
        {
            using var resp = await Http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength;

            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            long received = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;
                if (total is > 0)
                {
                    progress?.Report(Math.Clamp((received / (double)total.Value) * 100.0, 0, 100));
                }
            }

            File.Move(tmpPath, destPath, overwrite: true);
            progress?.Report(100);
            return destPath;
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    private static (int Major, int Minor, int Patch, string Pre) ParseVersion(string version)
    {
        var clean = (version ?? string.Empty).Trim();
        if (clean.StartsWith('v') || clean.StartsWith('V')) clean = clean[1..];

        var plusIdx = clean.IndexOf('+');
        if (plusIdx >= 0) clean = clean[..plusIdx];

        var pre = string.Empty;
        var dashIdx = clean.IndexOf('-');
        if (dashIdx >= 0)
        {
            pre = clean[(dashIdx + 1)..];
            clean = clean[..dashIdx];
        }

        var parts = clean.Split('.');
        var maj = parts.Length > 0 && int.TryParse(parts[0], out var m) ? m : 0;
        var min = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 0;
        var pat = parts.Length > 2 && int.TryParse(parts[2], out var p) ? p : 0;
        return (maj, min, pat, pre);
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Ditto", CurrentVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }
}
