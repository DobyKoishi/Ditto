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
    public const string CurrentVersion = "0.8.0";
    public const string DefaultRepoSlug = "DobyKoishi/Ditto";
    public const int MaxArchiveEntries = 4096;
    public const long MaxArchiveUncompressedBytes = 1024L * 1024 * 1024;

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
        foreach (var rawLine in sha256SumsContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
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

    public static Task<StagedUpdateResult> DownloadAndStageUpdateAsync(
        UpdateCheckResult update,
        string installDir,
        string? externalRuntimeBinDir = null,
        IProgress<UpdateInstallProgress>? progress = null,
        CancellationToken ct = default)
        => DownloadAndStageUpdateAsync(
            update,
            installDir,
            externalRuntimeBinDir,
            progress,
            Http,
            tempBaseDir: null,
            ct);

    internal static async Task<StagedUpdateResult> DownloadAndStageUpdateAsync(
        UpdateCheckResult update,
        string installDir,
        string? externalRuntimeBinDir,
        IProgress<UpdateInstallProgress>? progress,
        HttpClient httpClient,
        string? tempBaseDir = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.AssetDownloadUrl))
        {
            throw new InvalidOperationException("No downloadable zip asset found in release.");
        }

        if (string.IsNullOrWhiteSpace(update.Sha256AssetDownloadUrl))
        {
            throw new InvalidDataException("Release is missing SHA256SUMS.txt checksum metadata.");
        }

        var safeVer = Regex.Replace(update.LatestVersion ?? "latest", @"[^a-zA-Z0-9._-]", "_");
        var tempRoot = string.IsNullOrWhiteSpace(tempBaseDir) ? Path.GetTempPath() : tempBaseDir;
        var stageDir = Path.Combine(tempRoot, "DittoUpdate", $"{safeVer}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            var zipName = Path.GetFileName(string.IsNullOrWhiteSpace(update.AssetName) ? $"Ditto-{safeVer}.zip" : update.AssetName);
            var zipPath = Path.Combine(stageDir, zipName);
            var tmpPath = zipPath + ".tmp";

            progress?.Report(new UpdateInstallProgress("downloading", 0));
            try
            {
                using var resp = await httpClient.GetAsync(update.AssetDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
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

            progress?.Report(new UpdateInstallProgress("verifying", 85));
            string sumsText;
            try
            {
                sumsText = await httpClient.GetStringAsync(update.Sha256AssetDownloadUrl, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("Failed to download SHA256SUMS.txt checksum file.", ex);
            }

            var expected = ParseExpectedSha256(sumsText, zipName);
            if (string.IsNullOrWhiteSpace(expected))
            {
                throw new InvalidDataException($"SHA256SUMS.txt does not contain a checksum entry for '{zipName}'.");
            }

            await using (var fs = File.OpenRead(zipPath))
            {
                var actualBytes = await SHA256.HashDataAsync(fs, ct);
                var actual = Convert.ToHexString(actualBytes).ToLowerInvariant();
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"SHA-256 mismatch (expected {expected[..12]}..., got {actual[..12]}...).");
                }
            }

            progress?.Report(new UpdateInstallProgress("extracting", 92));
            var extractedDir = Path.Combine(stageDir, "extracted");
            Directory.CreateDirectory(extractedDir);
            ExtractZipSafely(zipPath, extractedDir);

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
                TryDeleteDirectory(stageDir);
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
        catch
        {
            TryDeleteDirectory(stageDir);
            throw;
        }
    }

    public static void ExtractZipSafely(
        string zipPath,
        string destinationDir,
        int maxEntries = MaxArchiveEntries,
        long maxTotalUncompressedBytes = MaxArchiveUncompressedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTotalUncompressedBytes);

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > maxEntries)
        {
            throw new InvalidDataException($"Update archive exceeds maximum entry count ({archive.Entries.Count} > {maxEntries}).");
        }

        var fullRoot = Path.GetFullPath(destinationDir);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullRoot += Path.DirectorySeparatorChar;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var validated = new List<(ZipArchiveEntry Entry, string FullDestination, bool IsDirectory)>(archive.Entries.Count);
        long declaredTotalBytes = 0;

        // Pass 1: Validate every entry before creating or writing any file on disk.
        foreach (var entry in archive.Entries)
        {
            var rawName = entry.FullName;
            if (string.IsNullOrWhiteSpace(rawName) || rawName.Contains('\0'))
            {
                throw new InvalidDataException("Update archive contains an empty or invalid entry path.");
            }

            if (rawName.StartsWith('/') || rawName.StartsWith('\\') || rawName.Contains(':') || Path.IsPathRooted(rawName))
            {
                throw new InvalidDataException($"Update archive entry '{rawName}' uses a rooted or drive-qualified path.");
            }

            var unixFileType = ((uint)entry.ExternalAttributes >> 16) & 0xF000u;
            if (unixFileType == 0xA000u)
            {
                throw new InvalidDataException($"Update archive entry '{rawName}' is a symbolic link, which is not allowed.");
            }
            if (unixFileType != 0u && unixFileType != 0x8000u && unixFileType != 0x4000u)
            {
                throw new InvalidDataException($"Update archive entry '{rawName}' has an unsupported special file type.");
            }

            var dosAttributes = (FileAttributes)(entry.ExternalAttributes & 0xFFFF);
            if (dosAttributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidDataException($"Update archive entry '{rawName}' is a reparse point, which is not allowed.");
            }

            var isDirectory = rawName.EndsWith('/') || rawName.EndsWith('\\');
            var normalized = rawName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            var fullDest = Path.GetFullPath(Path.Combine(fullRoot, normalized));

            if (isDirectory)
            {
                var fullDestDir = fullDest.EndsWith(Path.DirectorySeparatorChar)
                    ? fullDest
                    : fullDest + Path.DirectorySeparatorChar;
                if (!fullDestDir.StartsWith(fullRoot, comparison))
                {
                    throw new InvalidDataException($"Update archive directory entry '{rawName}' escapes extraction root.");
                }
            }
            else
            {
                if (fullDest.Length <= fullRoot.Length || !fullDest.StartsWith(fullRoot, comparison))
                {
                    throw new InvalidDataException($"Update archive entry '{rawName}' escapes extraction root.");
                }

                if (entry.Length < 0 || entry.Length > maxTotalUncompressedBytes - declaredTotalBytes)
                {
                    throw new InvalidDataException($"Update archive uncompressed size exceeds limit of {maxTotalUncompressedBytes} bytes.");
                }
                declaredTotalBytes += entry.Length;
            }

            validated.Add((entry, fullDest, isDirectory));
        }

        // Pass 2: Extract validated entries while enforcing actual decompressed byte budget.
        Directory.CreateDirectory(destinationDir);
        long actualTotalBytes = 0;
        var buffer = new byte[81920];
        foreach (var (entry, fullDest, isDirectory) in validated)
        {
            if (isDirectory)
            {
                Directory.CreateDirectory(fullDest);
                continue;
            }

            var parentDir = Path.GetDirectoryName(fullDest);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            using var src = entry.Open();
            using var dst = new FileStream(fullDest, FileMode.Create, FileAccess.Write, FileShare.None);
            int read;
            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                actualTotalBytes += read;
                if (actualTotalBytes > maxTotalUncompressedBytes)
                {
                    throw new InvalidDataException($"Update archive decompressed payload exceeds limit of {maxTotalUncompressedBytes} bytes.");
                }
                dst.Write(buffer, 0, read);
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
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
if (Get-Process -Id $parentPid -ErrorAction SilentlyContinue) {{
    [Console]::Error.WriteLine(""Parent process $parentPid did not exit within 30 seconds. Aborting update."")
    exit 1
}}
Start-Sleep -Milliseconds 400

$preserveExact = @(
    'ditto-portable.txt',
    'ditto-config.json',
    'ditto-window.json',
    'playtime.json',
    'mod-profiles.json',
    'settings.ini',
    'bindings.ini',
    'core\settings.ini',
    'core\bindings.ini',
    'core\render.pack',
    'core\render.pack.vendor',
    'core\render.pipelines',
    'core\hustler.exe',
    'core\game-dir.txt'
)
$preservePrefixes = @(
    'saves\',
    'core\saves\',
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

    public static ProcessStartInfo BuildApplyScriptStartInfo(string scriptPath)
    {
        if (string.IsNullOrWhiteSpace(scriptPath))
        {
            throw new ArgumentException("Script path must not be empty.", nameof(scriptPath));
        }

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        return psi;
    }

    public static void LaunchApplyScript(string scriptPath)
    {
        Process.Start(BuildApplyScriptStartInfo(scriptPath));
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

    public static Task<string> DownloadAssetAsync(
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

        return DownloadAssetAsync(downloadUrl, fileName, downloadsDir, Http, progress, ct);
    }

    internal static async Task<string> DownloadAssetAsync(
        string downloadUrl,
        string fileName,
        string destinationDir,
        HttpClient httpClient,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(destinationDir);
        var safeName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "ditto-update.zip" : fileName);
        var destPath = Path.Combine(destinationDir, safeName);
        var tmpPath = destPath + ".tmp";

        try
        {
            using var resp = await httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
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
                        progress?.Report(Math.Clamp((received / (double)total.Value) * 100.0, 0, 100));
                    }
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
