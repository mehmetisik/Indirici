namespace Indirici.Core;

public static class Format
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Bytes(long bytes)
    {
        if (bytes < 0) return "?";
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.##} {Units[unit]}";
    }

    public static string Speed(double bytesPerSecond) =>
        bytesPerSecond <= 0 ? "" : Bytes((long)bytesPerSecond) + "/s";

    public static string Eta(long total, long downloaded, double speed)
    {
        if (total <= 0 || speed <= 1) return "";
        var seconds = (total - downloaded) / speed;
        if (seconds > 99 * 3600) return "∞";
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}sa {t.Minutes}dk" :
               t.TotalMinutes >= 1 ? $"{t.Minutes}dk {t.Seconds}sn" :
               $"{t.Seconds}sn";
    }

    public static string Status(DownloadTask task) => task.Status switch
    {
        DownloadStatus.Queued => "Sırada",
        DownloadStatus.Probing => task.Phase ?? "Bağlanıyor…",
        DownloadStatus.Downloading => task.Phase ?? "İndiriliyor",
        DownloadStatus.Paused => "Duraklatıldı",
        DownloadStatus.Completed => "Tamamlandı",
        DownloadStatus.Failed => "Hata: " + task.Error,
        _ => "",
    };
}
