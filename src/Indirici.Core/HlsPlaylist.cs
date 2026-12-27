using System.Globalization;
using System.Text.RegularExpressions;

namespace Indirici.Core;

/// <summary>AES-128 anahtarı. Iv null ise parçanın sıra numarası kullanılır (HLS standardı).</summary>
public sealed record HlsKey(Uri Uri, byte[]? Iv);

public sealed record HlsMap(Uri Uri, long? RangeStart, long? RangeLength);

public sealed record HlsSegment(Uri Uri, long? RangeStart, long? RangeLength, HlsKey? Key, long Sequence, int MapIndex);

public sealed class HlsMediaPlaylist
{
    public List<HlsSegment> Segments { get; } = [];
    public List<HlsMap> Maps { get; } = [];
    /// <summary>SAMPLE-AES, Widevine, FairPlay, PlayReady: indirilemez.</summary>
    public bool Drm { get; set; }
    public bool HasEndList { get; set; }
}

public sealed record HlsVariant(Uri Uri, long Bandwidth, int Height, string? AudioGroup);

public sealed record HlsRendition(string Type, string GroupId, Uri? Uri, bool IsDefault, string? Language);

/// <summary>HLS (.m3u8) oynatma listesi okuyucu. Adı ya da içerik türü ne olursa olsun içeriğe bakar.</summary>
public static partial class HlsParser
{
    [GeneratedRegex("""([A-Z0-9-]+)=("[^"]*"|[^,]*)""")]
    private static partial Regex AttributeRegex();

    public static bool IsPlaylist(string text) => text.TrimStart('﻿', ' ', '\r', '\n', '\t').StartsWith("#EXTM3U", StringComparison.Ordinal);

    public static bool IsMaster(string text) => text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal);

    public static Dictionary<string, string> Attributes(string list)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AttributeRegex().Matches(list))
            result[m.Groups[1].Value] = m.Groups[2].Value.Trim('"');
        return result;
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    public static (List<HlsVariant> Variants, List<HlsRendition> Renditions) ParseMaster(string text, Uri baseUri)
    {
        var variants = new List<HlsVariant>();
        var renditions = new List<HlsRendition>();
        Dictionary<string, string>? pending = null;

        foreach (var line in Lines(text))
        {
            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                pending = Attributes(line[18..]);
            }
            else if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            {
                var a = Attributes(line[13..]);
                renditions.Add(new HlsRendition(
                    a.GetValueOrDefault("TYPE", ""),
                    a.GetValueOrDefault("GROUP-ID", ""),
                    a.TryGetValue("URI", out var u) ? new Uri(baseUri, u) : null,
                    a.GetValueOrDefault("DEFAULT", "") == "YES",
                    a.GetValueOrDefault("LANGUAGE")));
            }
            else if (!line.StartsWith('#') && pending is not null)
            {
                long.TryParse(pending.GetValueOrDefault("BANDWIDTH", "0"), out var bw);
                int height = 0;
                if (pending.TryGetValue("RESOLUTION", out var res) && res.Split('x') is [_, var h])
                    int.TryParse(h, out height);
                variants.Add(new HlsVariant(new Uri(baseUri, line), bw, height, pending.GetValueOrDefault("AUDIO")));
                pending = null;
            }
        }
        return (variants, renditions);
    }

    public static HlsMediaPlaylist ParseMedia(string text, Uri baseUri)
    {
        var playlist = new HlsMediaPlaylist();
        long sequence = 0;
        HlsKey? key = null;
        int mapIndex = -1;
        long? rangeLength = null, rangeOffset = null;
        var lastEnd = new Dictionary<Uri, long>();

        foreach (var line in Lines(text))
        {
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                long.TryParse(line[22..], NumberStyles.Integer, CultureInfo.InvariantCulture, out sequence);
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal) || line.StartsWith("#EXT-X-SESSION-KEY:", StringComparison.Ordinal))
            {
                var a = Attributes(line[(line.IndexOf(':') + 1)..]);
                var method = a.GetValueOrDefault("METHOD", "NONE");
                var format = a.GetValueOrDefault("KEYFORMAT", "identity");
                if (method == "NONE")
                {
                    key = null;
                }
                else if (method == "AES-128" && format == "identity" && a.TryGetValue("URI", out var keyUri))
                {
                    key = new HlsKey(new Uri(baseUri, keyUri), a.TryGetValue("IV", out var iv) ? ParseIv(iv) : null);
                }
                else
                {
                    playlist.Drm = true;
                }
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var a = Attributes(line[11..]);
                if (a.TryGetValue("URI", out var mapUri))
                {
                    var (len, off) = a.TryGetValue("BYTERANGE", out var br) ? ParseRange(br) : (null, null);
                    playlist.Maps.Add(new HlsMap(new Uri(baseUri, mapUri), off ?? (len is null ? null : 0), len));
                    mapIndex = playlist.Maps.Count - 1;
                }
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                (rangeLength, rangeOffset) = ParseRange(line[17..]);
            }
            else if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))
            {
                playlist.HasEndList = true;
            }
            else if (!line.StartsWith('#'))
            {
                var uri = new Uri(baseUri, line);
                long? start = null;
                if (rangeLength is { } len)
                {
                    start = rangeOffset ?? lastEnd.GetValueOrDefault(uri, 0);
                    lastEnd[uri] = start.Value + len;
                }
                playlist.Segments.Add(new HlsSegment(uri, start, rangeLength, key, sequence, mapIndex));
                sequence++;
                rangeLength = rangeOffset = null;
            }
        }
        return playlist;
    }

    private static (long? Length, long? Offset) ParseRange(string value)
    {
        var parts = value.Trim('"').Split('@');
        long? len = long.TryParse(parts[0], out var l) ? l : null;
        long? off = parts.Length > 1 && long.TryParse(parts[1], out var o) ? o : null;
        return (len, off);
    }

    private static byte[]? ParseIv(string value)
    {
        var hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value[2..] : value;
        try
        {
            var bytes = Convert.FromHexString(hex.PadLeft(32, '0'));
            return bytes.Length == 16 ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Kalite seçimi: en yüksek çözünürlük, eşitse en yüksek bit hızı. maxHeight verilirse onu aşmayan en iyisi;
    /// hiçbiri sığmıyorsa en küçüğü. (Çözünürlüğü bilinmeyen varyantlar bit hızına göre sıralanır.)
    /// </summary>
    public static HlsVariant Best(IEnumerable<HlsVariant> variants, int maxHeight = 0)
    {
        var list = variants.ToList();
        if (maxHeight > 0)
        {
            var fitting = list.Where(v => v.Height == 0 || v.Height <= maxHeight).ToList();
            if (fitting.Count > 0) list = fitting;
            else return list.OrderBy(v => v.Height).ThenByDescending(v => v.Bandwidth).First();
        }
        return list.OrderByDescending(v => v.Height).ThenByDescending(v => v.Bandwidth).First();
    }
}
