using System.Buffers.Binary;

namespace Ditto.Core.Services;

public sealed record GalleryPhotoItem(
    string FilePath,
    string FileName,
    long FileSizeBytes,
    DateTime CapturedAtUtc,
    int Width,
    int Height)
{
    public string DimensionsText => Width > 0 && Height > 0 ? $"{Width} x {Height}" : string.Empty;
    public string FileSizeText => FileSizeBytes >= 1024 * 1024
        ? $"{FileSizeBytes / (1024.0 * 1024.0):0.0} MB"
        : $"{Math.Max(1, FileSizeBytes / 1024.0):0} KB";
}

public sealed record GalleryImportResult(int CopiedCount, int SkippedCount, int SourcesScanned);

/// <summary>
/// Manages Ditto Photo Mode screenshots stored under &lt;DataDir&gt;\screenshots (VODKA-compatible).
/// Reads PNG/JPEG/BMP header dimensions without decoding full pixel buffers into RAM.
/// </summary>
public static class GalleryService
{
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];

    public static string GetScreenshotsDirectory(string? dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir)) return string.Empty;
        return Path.Combine(dataDir, "screenshots");
    }

    public static IReadOnlyList<GalleryPhotoItem> ListPhotos(string? dataDir)
    {
        var primary = GetScreenshotsDirectory(dataDir);
        if (string.IsNullOrWhiteSpace(primary)) return [];

        var dirs = new List<string> { primary };
        var parent = Directory.GetParent(dataDir!);
        if (parent is not null)
        {
            var alt = Path.Combine(parent.FullName, "screenshots");
            if (!string.Equals(alt, primary, StringComparison.OrdinalIgnoreCase) && Directory.Exists(alt))
            {
                dirs.Add(alt);
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<GalleryPhotoItem>();

        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                var ext = Path.GetExtension(file);
                if (!Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) continue;
                var full = Path.GetFullPath(file);
                if (!seen.Add(full)) continue;

                try
                {
                    var fi = new FileInfo(full);
                    var (w, h) = ReadImageDimensions(full, ext);
                    items.Add(new GalleryPhotoItem(full, fi.Name, fi.Length, fi.LastWriteTimeUtc, w, h));
                }
                catch
                {
                    // Skip unreadable or partially written screenshot.
                }
            }
        }

        return items.OrderByDescending(p => p.CapturedAtUtc).ThenByDescending(p => p.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static GalleryImportResult ImportFromSiblingDirectories(string? dataDir, string? baseRoot = null)
    {
        var destDir = GetScreenshotsDirectory(dataDir);
        if (string.IsNullOrWhiteSpace(destDir)) return new GalleryImportResult(0, 0, 0);

        var sourceDirs = FindSiblingScreenshotDirectories(baseRoot, destDir);
        if (sourceDirs.Count == 0) return new GalleryImportResult(0, 0, 0);

        Directory.CreateDirectory(destDir);
        var copied = 0;
        var skipped = 0;

        foreach (var srcDir in sourceDirs)
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(srcDir, "*", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                var ext = Path.GetExtension(file);
                if (!Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) continue;
                var name = Path.GetFileName(file);
                var dstPath = Path.Combine(destDir, name);
                if (File.Exists(dstPath))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    File.Copy(file, dstPath, overwrite: false);
                    File.SetLastWriteTimeUtc(dstPath, File.GetLastWriteTimeUtc(file));
                    copied++;
                }
                catch
                {
                    skipped++;
                }
            }
        }

        return new GalleryImportResult(copied, skipped, sourceDirs.Count);
    }

    public static bool DeletePhoto(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        File.Delete(filePath);
        return true;
    }

    public static IReadOnlyList<string> FindSiblingScreenshotDirectories(string? baseRoot, string? excludeDir = null)
    {
        var roots = new List<string>();
        void AddRoot(string? p)
        {
            if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p) && !roots.Contains(p, StringComparer.OrdinalIgnoreCase))
            {
                roots.Add(p);
            }
        }

        if (!string.IsNullOrWhiteSpace(baseRoot))
        {
            AddRoot(baseRoot);
        }
        else
        {
            var cur = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 10 && cur is not null; i++)
            {
                AddRoot(cur.FullName);
                cur = cur.Parent;
            }
            AddRoot(Environment.CurrentDirectory);
        }

        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excludeFull = string.IsNullOrWhiteSpace(excludeDir) ? null : Path.GetFullPath(excludeDir);
        string[] relCandidates =
        [
            Path.Combine("vodka-win64", "data", "screenshots"),
            Path.Combine("larp-more-better", "screenshots"),
            Path.Combine("larp-more-better", "data", "screenshots")
        ];

        foreach (var root in roots)
        {
            foreach (var rel in relCandidates)
            {
                var cand = Path.Combine(root, rel);
                if (!Directory.Exists(cand)) continue;
                var full = Path.GetFullPath(cand);
                if (excludeFull is not null && string.Equals(full, excludeFull, StringComparison.OrdinalIgnoreCase)) continue;
                found.Add(full);
            }
        }

        return found.ToList();
    }

    public static (int Width, int Height) ReadImageDimensions(string path, string ext)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase))
            {
                Span<byte> hdr = stackalloc byte[24];
                if (fs.Read(hdr) == 24 && hdr[0] == 0x89 && hdr[1] == (byte)'P' && hdr[2] == (byte)'N' && hdr[3] == (byte)'G')
                {
                    return (BinaryPrimitives.ReadInt32BigEndian(hdr[16..20]), BinaryPrimitives.ReadInt32BigEndian(hdr[20..24]));
                }
            }
            else if (ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase))
            {
                Span<byte> hdr = stackalloc byte[26];
                if (fs.Read(hdr) == 26 && hdr[0] == (byte)'B' && hdr[1] == (byte)'M')
                {
                    return (Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(hdr[18..22])), Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(hdr[22..26])));
                }
            }
            else if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                return ReadJpegDimensions(fs);
            }
        }
        catch
        {
            // Ignore malformed headers.
        }
        return (0, 0);
    }

    private static (int Width, int Height) ReadJpegDimensions(Stream fs)
    {
        Span<byte> buf = stackalloc byte[9];
        if (fs.Read(buf[..2]) != 2 || buf[0] != 0xFF || buf[1] != 0xD8) return (0, 0);
        while (true)
        {
            var b = fs.ReadByte();
            if (b < 0) return (0, 0);
            if (b != 0xFF) continue;
            int marker;
            do { marker = fs.ReadByte(); } while (marker == 0xFF);
            if (marker < 0 || marker == 0xD9 || marker == 0xDA) return (0, 0);
            if (fs.Read(buf[..2]) != 2) return (0, 0);
            var segLen = BinaryPrimitives.ReadUInt16BigEndian(buf[..2]);
            if (segLen < 2) return (0, 0);
            if (marker is 0xC0 or 0xC1 or 0xC2)
            {
                if (fs.Read(buf[..5]) != 5) return (0, 0);
                return (BinaryPrimitives.ReadUInt16BigEndian(buf[3..5]), BinaryPrimitives.ReadUInt16BigEndian(buf[1..3]));
            }
            fs.Seek(segLen - 2, SeekOrigin.Current);
        }
    }
}
