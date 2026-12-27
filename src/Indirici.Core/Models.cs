using System.Text.Json.Serialization;

namespace Indirici.Core;

public enum DownloadStatus
{
    Queued,
    Probing,
    Downloading,
    Paused,
    Completed,
    Failed,
}

/// <summary>Dosyanın bir bağlantı tarafından indirilen bayt aralığı.</summary>
public sealed class Segment
{
    public long Start { get; set; }

    /// <summary>Dahil son bayt. Boyut bilinmiyorsa -1.</summary>
    public long End { get; set; } = -1;

    public long Downloaded { get; set; }

    [JsonIgnore] public bool Active { get; set; }

    /// <summary>Boyutu bilinmeyen tek parçalı indirmede akışın bittiğini işaretler.</summary>
    [JsonIgnore] public bool Finished { get; set; }

    [JsonIgnore] public long Position => Start + Downloaded;

    [JsonIgnore] public long Remaining => End < 0 ? long.MaxValue : Math.Max(0, End - Position + 1);

    [JsonIgnore] public bool IsComplete => Finished || (End >= 0 && Position > End);
}

/// <summary>Yarım kalan indirmeyi devam ettirmek için diske yazılan bilgiler.</summary>
public sealed class DownloadMetadata
{
    public int Version { get; set; } = 1;
    public string Url { get; set; } = "";
    public long TotalSize { get; set; } = -1;
    public bool SupportsRange { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public List<Segment> Segments { get; set; } = [];
}

public sealed record ProbeResult(
    long TotalSize,
    bool SupportsRange,
    string FileName,
    string? ETag,
    string? LastModified,
    string? ContentType);
