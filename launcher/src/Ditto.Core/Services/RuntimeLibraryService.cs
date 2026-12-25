using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ditto.Core.Services;

public sealed record RuntimeLibrarySpec(
    string Id,
    string NameEn,
    string NameZh,
    string DescEn,
    string DescZh,
    string SubFolder,
    string[] RequiredFiles,
    string[] OptionalFiles,
    bool SupportsDirectDownload,
    string SourceLabel,
    string OfficialUrl);

public sealed record RuntimeLibraryStatus(
    RuntimeLibrarySpec Spec,
    bool IsInstalled,
    string[] PresentFiles,
    string[] MissingFiles,
    string TargetDirectory);

public sealed record RuntimeDownloadProgress(
    string LibraryId,
    string StageKey,
    double Percent,
    long BytesReceived,
    long? TotalBytes);

public static class RuntimeLibraryService
{
    private const string FidelityFxBaseUrl =
        "https://raw.githubusercontent.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/v2.4.0/Kits/FidelityFX/signedbin/";

    private static readonly Dictionary<string, string> FsrSha256 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["amd_fidelityfx_loader_dx12.dll"] = "E2191D3C0828BE45EB8AFFD4E3EC0378F2293ADC345B772A7170EDCF3B021ECB",
        ["amd_fidelityfx_upscaler_dx12.dll"] = "AAD4FCCCCB29084A655F9A4F9F613BD22C8C03FB4A0F8840148CC6543B4CCACE",
        ["amd_fidelityfx_framegeneration_dx12.dll"] = "E6843252F58B0341A0D80F6A20BC0D840643EE95BC48C22CAC08745344577BB6"
    };

    private static readonly HttpClient Http = CreateClient();

    public static readonly IReadOnlyList<RuntimeLibrarySpec> Catalog =
    [
        new(
            "dlss",
            "NVIDIA DLSS SR & RR",
            "NVIDIA DLSS 超分与光线重建",
            "Required for DLSS Super Resolution (nvngx_dlss.dll) and Ray Reconstruction (nvngx_dlssd.dll).",
            "用于 DLSS 超分辨率 (nvngx_dlss.dll) 与光线重建 (nvngx_dlssd.dll)。",
            "dlss",
            ["nvngx_dlss.dll"],
            ["nvngx_dlssd.dll"],
            true,
            "NVIDIA/DLSS & Streamline SDK",
            "https://github.com/NVIDIA-RTX/Streamline/releases/latest"),
        new(
            "streamline",
            "NVIDIA Streamline (FG + Reflex)",
            "NVIDIA Streamline (帧生成 + Reflex)",
            "Required for DLSS Frame Generation and NVIDIA Reflex low-latency integration.",
            "用于 DLSS 帧生成与 NVIDIA Reflex 低延迟集成。",
            "streamline",
            ["sl.interposer.dll", "sl.common.dll", "sl.dlss_g.dll", "sl.reflex.dll"],
            ["sl.dlss.dll", "sl.dlss_d.dll", "sl.pcl.dll", "nvngx_dlssg.dll"],
            true,
            "NVIDIA-RTX/Streamline",
            "https://github.com/NVIDIA-RTX/Streamline/releases/latest"),
        new(
            "fsr",
            "AMD FidelityFX FSR 3 / 4",
            "AMD FidelityFX FSR 3 / 4",
            "Official signed AMD upscaling and frame generation DLLs (verified with SHA-256).",
            "AMD 官方签名超分与帧生成动态库（下载后自动校验 SHA-256）。",
            "fsr",
            [
                "amd_fidelityfx_loader_dx12.dll",
                "amd_fidelityfx_upscaler_dx12.dll",
                "amd_fidelityfx_framegeneration_dx12.dll"
            ],
            [],
            true,
            "GPUOpen FidelityFX-SDK v2.4.0",
            "https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/releases/tag/v2.4.0"),
        new(
            "xess",
            "Intel XeSS FG & XeLL",
            "Intel XeSS 帧生成与低延迟",
            "Official Intel XeSS Frame Generation (libxess_fg.dll) and XeLL (libxell.dll).",
            "Intel 官方 XeSS 帧生成 (libxess_fg.dll) 与 XeLL (libxell.dll)。",
            "xess",
            ["libxess_fg.dll", "libxell.dll"],
            [],
            true,
            "intel/xess",
            "https://github.com/intel/xess/releases/latest"),
        new(
            "reshade",
            "ReShade",
            "ReShade",
            "Optional post-processing injector loaded early before D3D12 init.",
            "可选后处理滤镜组件，在 D3D12 初始化前自动加载。",
            "reshade",
            ["ReShade64.dll"],
            ["dxgi.dll"],
            false,
            "reshade.me",
            "https://reshade.me"),
        new(
            "dlssnr",
            "DLSS 5 Neural Rendering",
            "DLSS 5 神经渲染组件",
            "Optional experimental model packages placed manually in dlssnr.",
            "可选实验性模型包，可手动放置于 dlssnr 目录中。",
            "dlssnr",
            [],
            [],
            false,
            "NVIDIA Official",
            "https://www.nvidia.com/en-us/software/nvidia-app/")
    ];

    public static IReadOnlyList<RuntimeLibraryStatus> InspectAll(string? runtimeExePath) =>
        Catalog.Select(spec => Inspect(spec, runtimeExePath)).ToList();

    public static string ResolveRuntimeBinDirectory(string? runtimeExePath)
    {
        if (!string.IsNullOrWhiteSpace(runtimeExePath))
        {
            var dir = Path.GetDirectoryName(runtimeExePath);
            if (!string.IsNullOrEmpty(dir)) return dir;
        }
        return RuntimeLaunchBuilder.GetBundledCoreDirectory();
    }

    public static RuntimeLibraryStatus Inspect(RuntimeLibrarySpec spec, string? runtimeExePath)
    {
        var binDir = ResolveRuntimeBinDirectory(runtimeExePath);
        var rootDir = !string.IsNullOrWhiteSpace(runtimeExePath)
            ? RuntimeLaunchBuilder.GetRuntimeRoot(runtimeExePath)
            : AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var targetDir = !string.IsNullOrWhiteSpace(binDir)
            ? Path.Combine(binDir, spec.SubFolder)
            : string.Empty;

        var present = new List<string>();
        var missing = new List<string>();

        if (spec.Id == "reshade")
        {
            var found = FindReShadeFile(binDir, rootDir);
            if (found is not null)
            {
                present.Add(Path.GetFileName(found));
            }
            else
            {
                missing.Add("ReShade64.dll");
            }
            return new RuntimeLibraryStatus(spec, found is not null, [.. present], [.. missing], targetDir);
        }

        if (spec.Id == "dlssnr")
        {
            var files = FindAnyFilesInDirs(
                Path.Combine(binDir, spec.SubFolder),
                Path.Combine(rootDir, spec.SubFolder));
            return new RuntimeLibraryStatus(spec, files.Count > 0, [.. files], [], targetDir);
        }

        foreach (var file in spec.RequiredFiles)
        {
            if (FindLibraryFile(binDir, rootDir, spec.SubFolder, file) is not null)
                present.Add(file);
            else
                missing.Add(file);
        }

        foreach (var file in spec.OptionalFiles)
        {
            if (FindLibraryFile(binDir, rootDir, spec.SubFolder, file) is not null)
                present.Add(file);
        }

        var installed = spec.RequiredFiles.Length > 0 && missing.Count == 0;
        return new RuntimeLibraryStatus(spec, installed, [.. present], [.. missing], targetDir);
    }

    public static bool HasFile(string? runtimeExePath, string subFolder, string fileName)
    {
        var binDir = !string.IsNullOrWhiteSpace(runtimeExePath)
            ? (Path.GetDirectoryName(runtimeExePath) ?? string.Empty)
            : string.Empty;
        var rootDir = !string.IsNullOrWhiteSpace(runtimeExePath)
            ? RuntimeLaunchBuilder.GetRuntimeRoot(runtimeExePath)
            : string.Empty;
        return FindLibraryFile(binDir, rootDir, subFolder, fileName) is not null;
    }

    public static string? FindLibraryFile(string binDir, string rootDir, string subFolder, string fileName)
    {
        string[] candidates =
        [
            !string.IsNullOrEmpty(binDir) ? Path.Combine(binDir, subFolder, fileName) : string.Empty,
            !string.IsNullOrEmpty(binDir) ? Path.Combine(binDir, fileName) : string.Empty,
            !string.IsNullOrEmpty(rootDir) ? Path.Combine(rootDir, subFolder, fileName) : string.Empty,
            !string.IsNullOrEmpty(rootDir) ? Path.Combine(rootDir, fileName) : string.Empty
        ];

        foreach (var path in candidates)
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
        }
        return null;
    }

    public static int ExtractDllsFromZip(
        string zipPath,
        string destinationDir,
        IReadOnlyCollection<string> wantedFileNames)
    {
        var wanted = new HashSet<string>(wantedFileNames, StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(destinationDir);
        var extracted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            if (!wanted.Contains(entry.Name)) continue;

            var normalized = entry.FullName.Replace('\\', '/').ToLowerInvariant();
            if (normalized.Contains("/development/") ||
                normalized.Contains("/debug/") ||
                normalized.Contains("/x86/") ||
                normalized.Contains("/win32/") ||
                normalized.Contains("/arm64/"))
            {
                continue;
            }

            if (extracted.Contains(entry.Name)) continue;

            var destPath = Path.Combine(destinationDir, entry.Name);
            var tmpPath = destPath + ".tmp";
            try
            {
                entry.ExtractToFile(tmpPath, overwrite: true);
                File.Move(tmpPath, destPath, overwrite: true);
                extracted.Add(entry.Name);
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }

        return extracted.Count;
    }

    public static bool VerifySha256(string filePath, string expectedHex)
    {
        if (!File.Exists(filePath) || string.IsNullOrWhiteSpace(expectedHex)) return false;
        using var stream = File.OpenRead(filePath);
        var hash = SHA256.HashData(stream);
        var actualHex = Convert.ToHexString(hash);
        return string.Equals(actualHex, expectedHex.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static async Task DownloadAndInstallAsync(
        string libraryId,
        string? runtimeExePath,
        IProgress<RuntimeDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var binDir = ResolveRuntimeBinDirectory(runtimeExePath);
        Directory.CreateDirectory(binDir);

        switch (libraryId.ToLowerInvariant())
        {
            case "fsr":
                await InstallFsrAsync(binDir, progress, ct);
                break;
            case "xess":
                await InstallXessAsync(binDir, progress, ct);
                break;
            case "dlss":
            case "streamline":
                await InstallStreamlineAndDlssAsync(libraryId, binDir, progress, ct);
                break;
            default:
                throw new NotSupportedException($"Direct download is not available for '{libraryId}'.");
        }
    }

    private static async Task InstallFsrAsync(
        string binDir,
        IProgress<RuntimeDownloadProgress>? progress,
        CancellationToken ct)
    {
        var destDir = Path.Combine(binDir, "fsr");
        Directory.CreateDirectory(destDir);
        var files = FsrSha256.Keys.ToList();

        for (var i = 0; i < files.Count; i++)
        {
            var fileName = files[i];
            var expectedHash = FsrSha256[fileName];
            var url = FidelityFxBaseUrl + fileName;
            var tmpPath = Path.Combine(Path.GetTempPath(), $"ditto-{Guid.NewGuid():N}-{fileName}");
            var destPath = Path.Combine(destDir, fileName);

            try
            {
                var basePct = (i / (double)files.Count) * 100.0;
                var slicePct = 100.0 / files.Count;
                await DownloadFileAsync(url, tmpPath, (recv, total) =>
                {
                    var frac = total is > 0 ? Math.Clamp(recv / (double)total.Value, 0, 1) : 0.5;
                    progress?.Report(new RuntimeDownloadProgress("fsr", "RtDownloading", basePct + frac * slicePct * 0.85, recv, total));
                }, ct);

                progress?.Report(new RuntimeDownloadProgress("fsr", "RtVerifying", basePct + slicePct * 0.92, 0, null));
                if (!VerifySha256(tmpPath, expectedHash))
                {
                    throw new InvalidDataException($"SHA-256 verification failed for {fileName}.");
                }

                File.Move(tmpPath, destPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }

        progress?.Report(new RuntimeDownloadProgress("fsr", "RtInstalled", 100, 0, null));
    }

    private static async Task InstallXessAsync(
        string binDir,
        IProgress<RuntimeDownloadProgress>? progress,
        CancellationToken ct)
    {
        progress?.Report(new RuntimeDownloadProgress("xess", "RtResolving", 2, 0, null));
        var assetUrl = await ResolveGitHubAssetUrlAsync(
            "intel/xess",
            name => name.StartsWith("XeSS_SDK", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
            ct);

        var tmpZip = Path.Combine(Path.GetTempPath(), $"ditto-xess-{Guid.NewGuid():N}.zip");
        try
        {
            await DownloadFileAsync(assetUrl, tmpZip, (recv, total) =>
            {
                var frac = total is > 0 ? Math.Clamp(recv / (double)total.Value, 0, 1) : 0.5;
                progress?.Report(new RuntimeDownloadProgress("xess", "RtDownloading", 5 + frac * 80, recv, total));
            }, ct);

            progress?.Report(new RuntimeDownloadProgress("xess", "RtInstalling", 90, 0, null));
            var destDir = Path.Combine(binDir, "xess");
            var count = ExtractDllsFromZip(tmpZip, destDir, ["libxess_fg.dll", "libxell.dll"]);
            if (count < 2)
            {
                throw new InvalidDataException("Expected XeSS DLLs were not found inside the official release archive.");
            }
        }
        finally
        {
            if (File.Exists(tmpZip))
            {
                try { File.Delete(tmpZip); } catch { }
            }
        }

        progress?.Report(new RuntimeDownloadProgress("xess", "RtInstalled", 100, 0, null));
    }

    private static async Task InstallStreamlineAndDlssAsync(
        string requestedId,
        string binDir,
        IProgress<RuntimeDownloadProgress>? progress,
        CancellationToken ct)
    {
        progress?.Report(new RuntimeDownloadProgress(requestedId, "RtResolving", 2, 0, null));
        var assetUrl = await ResolveGitHubAssetUrlAsync(
            "NVIDIA-RTX/Streamline",
            name => name.Contains("streamline-sdk", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
            ct);

        var tmpZip = Path.Combine(Path.GetTempPath(), $"ditto-sl-{Guid.NewGuid():N}.zip");
        try
        {
            await DownloadFileAsync(assetUrl, tmpZip, (recv, total) =>
            {
                var frac = total is > 0 ? Math.Clamp(recv / (double)total.Value, 0, 1) : 0.5;
                progress?.Report(new RuntimeDownloadProgress(requestedId, "RtDownloading", 5 + frac * 80, recv, total));
            }, ct);

            progress?.Report(new RuntimeDownloadProgress(requestedId, "RtInstalling", 88, 0, null));

            var dlssDir = Path.Combine(binDir, "dlss");
            var slDir = Path.Combine(binDir, "streamline");

            // Streamline SDK ships both DLSS SR/RR and Streamline FG/Reflex binaries.
            var slCount = ExtractDllsFromZip(tmpZip, slDir,
            [
                "sl.interposer.dll",
                "sl.common.dll",
                "sl.dlss.dll",
                "sl.dlss_d.dll",
                "sl.dlss_g.dll",
                "sl.pcl.dll",
                "sl.reflex.dll",
                "nvngx_dlss.dll",
                "nvngx_dlssg.dll"
            ]);
            var dlssCount = ExtractDllsFromZip(tmpZip, dlssDir, ["nvngx_dlss.dll", "nvngx_dlssd.dll"]);

            if (requestedId == "streamline" && slCount == 0)
            {
                throw new InvalidDataException("Streamline DLLs were not found inside the official release archive.");
            }
            if (requestedId == "dlss" && dlssCount == 0)
            {
                throw new InvalidDataException("DLSS DLLs were not found inside the official release archive.");
            }
        }
        finally
        {
            if (File.Exists(tmpZip))
            {
                try { File.Delete(tmpZip); } catch { }
            }
        }

        progress?.Report(new RuntimeDownloadProgress(requestedId, "RtInstalled", 100, 0, null));
    }

    private static async Task<string> ResolveGitHubAssetUrlAsync(
        string repoSlug,
        Func<string, bool> predicate,
        CancellationToken ct)
    {
        var apiUrl = $"https://api.github.com/repos/{repoSlug}/releases/latest";
        using var resp = await Http.GetAsync(apiUrl, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                if (!string.IsNullOrEmpty(url) && predicate(name))
                {
                    return url;
                }
            }
        }
        throw new FileNotFoundException($"No matching release asset found in {repoSlug}.");
    }

    private static async Task DownloadFileAsync(
        string url,
        string destPath,
        Action<long, long?> onProgress,
        CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength;

        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long received = 0;
        var lastTick = Environment.TickCount64;
        int read;
        while ((read = await src.ReadAsync(buffer, ct)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            received += read;
            var now = Environment.TickCount64;
            if (now - lastTick >= 80 || (total.HasValue && received >= total.Value))
            {
                lastTick = now;
                onProgress(received, total);
            }
        }
    }

    private static string? FindReShadeFile(string binDir, string rootDir)
    {
        string[] candidates =
        [
            !string.IsNullOrEmpty(binDir) ? Path.Combine(binDir, "dxgi.dll") : string.Empty,
            !string.IsNullOrEmpty(binDir) ? Path.Combine(binDir, "ReShade64.dll") : string.Empty,
            !string.IsNullOrEmpty(binDir) ? Path.Combine(binDir, "reshade", "ReShade64.dll") : string.Empty,
            !string.IsNullOrEmpty(rootDir) ? Path.Combine(rootDir, "ReShade64.dll") : string.Empty,
            !string.IsNullOrEmpty(rootDir) ? Path.Combine(rootDir, "reshade", "ReShade64.dll") : string.Empty,
            !string.IsNullOrEmpty(rootDir) ? Path.Combine(rootDir, "mods", "ReShade64.dll") : string.Empty
        ];
        foreach (var path in candidates)
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
        }
        return null;
    }

    private static List<string> FindAnyFilesInDirs(params string[] dirs)
    {
        var list = new List<string>();
        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir))
                {
                    var name = Path.GetFileName(f);
                    if (!list.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(name);
                    }
                }
            }
            catch { }
        }
        return list;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Ditto", UpdateCheckService.CurrentVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }
}
