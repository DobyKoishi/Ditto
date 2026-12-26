using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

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
    string? ErrorMessage);

public static class UpdateCheckService
{
    public const string CurrentVersion = "0.7.1";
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
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var aName = asset.TryGetProperty("name", out var an) ? an.GetString() ?? string.Empty : string.Empty;
                    var aUrl = asset.TryGetProperty("browser_download_url", out var au) ? au.GetString() ?? string.Empty : string.Empty;
                    if (!string.IsNullOrEmpty(aUrl) && aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        assetName = aName;
                        assetUrl = aUrl;
                        break;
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
                null);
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
