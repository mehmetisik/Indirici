using System.Text;

namespace Indirici.Core;

public static class FileNameHelper
{
    private const string Fallback = "indirme";

    private static readonly Dictionary<string, string> ExtensionByMime = new(StringComparer.OrdinalIgnoreCase)
    {
        ["video/mp4"] = ".mp4",
        ["video/webm"] = ".webm",
        ["video/x-matroska"] = ".mkv",
        ["video/quicktime"] = ".mov",
        ["audio/mpeg"] = ".mp3",
        ["audio/mp4"] = ".m4a",
        ["audio/ogg"] = ".ogg",
        ["application/pdf"] = ".pdf",
        ["application/zip"] = ".zip",
        ["application/x-zip-compressed"] = ".zip",
        ["application/x-7z-compressed"] = ".7z",
        ["application/vnd.rar"] = ".rar",
        ["application/x-msdownload"] = ".exe",
        ["application/x-msi"] = ".msi",
        ["image/jpeg"] = ".jpg",
        ["image/png"] = ".png",
        ["image/gif"] = ".gif",
        ["image/webp"] = ".webp",
        ["text/plain"] = ".txt",
    };

    public static string FromUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            var last = Uri.UnescapeDataString(uri.Segments.LastOrDefault() ?? "").Trim('/');
            if (!string.IsNullOrWhiteSpace(last))
                return Sanitize(last);
        }
        catch (UriFormatException)
        {
        }
        return Fallback;
    }

    public static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);

        var result = sb.ToString().Trim().TrimEnd('.');
        if (result.Length > 180)
        {
            var ext = Path.GetExtension(result);
            if (ext.Length > 20) ext = "";
            result = result[..(180 - ext.Length)] + ext;
        }
        return string.IsNullOrWhiteSpace(result) ? Fallback : result;
    }

    public static string EnsureExtension(string name, string? contentType)
    {
        if (Path.HasExtension(name) || contentType is null)
            return name;
        return ExtensionByMime.TryGetValue(contentType, out var ext) ? name + ext : name;
    }

    /// <summary>Klasörde var olan bir dosyanın (veya yarım indirmenin) üzerine yazmamak için ad üretir.</summary>
    public static string MakeUnique(string folder, string name, bool considerPartFiles = true)
    {
        var baseName = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 0; ; i++)
        {
            var candidate = i == 0 ? name : $"{baseName} ({i}){ext}";
            var full = Path.Combine(folder, candidate);
            if (File.Exists(full)) continue;
            if (considerPartFiles && File.Exists(full + HttpDownloadTask.PartExtension)) continue;
            return candidate;
        }
    }
}
