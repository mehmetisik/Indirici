using System.ComponentModel;
using System.Windows.Media;
using Indirici.Core;

namespace Indirici.App;

/// <summary>Listede bir satır. Zamanlayıcı her saniye Refresh() çağırır; yalnız değişen satır yeniden çizilir.</summary>
public sealed class DownloadItem(DownloadTask task) : INotifyPropertyChanged
{
    /// <summary>İlerleme çizgisinin tam boyu; "Durum" sütununun iç genişliğine yakın.</summary>
    private const double FullBar = 120;

    public event PropertyChangedEventHandler? PropertyChanged;

    private (DownloadStatus, long, long, long, int, string?, string, bool) _last;

    public DownloadTask Task { get; } = task;

    public bool CanResume => Task.Status is DownloadStatus.Paused or DownloadStatus.Failed;
    public bool CanPause => Task.Status is DownloadStatus.Queued or DownloadStatus.Probing or DownloadStatus.Downloading
        || Task.WaitingForConnection;
    public bool IsCompleted => Task.Status == DownloadStatus.Completed;

    public ImageSource? Icon => FileIcons.Get(FileName);
    public string FileName => Task.DisplayName;
    public string SizeText => Task.TotalSize >= 0 ? Format.Bytes(Task.TotalSize) : "";
    private double Progress => Task.TotalSize > 0 ? Math.Clamp(Task.Downloaded * 100.0 / Task.TotalSize, 0, 100) : 0;
    private string ProgressText => Task.TotalSize > 0
        ? $"%{Progress:0.0}"
        : Task.Downloaded > 0 ? Format.Bytes(Task.Downloaded) : "";
    public double BarWidth => IsCompleted ? 0 : Progress / 100 * FullBar;

    public string SpeedText => Task.Status == DownloadStatus.Downloading ? Format.Speed(Task.Speed) : "";
    public string EtaText => Task.Status == DownloadStatus.Downloading
        ? Format.Eta(Task.TotalSize, Task.Downloaded, Task.Speed)
        : "";
    public string ConnectionsText => Task.Status == DownloadStatus.Downloading ? Task.ActiveConnections.ToString() : "";

    public string StatusText => Task.Status switch
    {
        DownloadStatus.Downloading => ProgressText.Length > 0 ? ProgressText : "İndiriliyor",
        DownloadStatus.Paused => ProgressText.Length > 0 ? "Durduruldu " + ProgressText : "Durduruldu",
        DownloadStatus.Probing => "Bağlanıyor…",
        DownloadStatus.Failed => Task.WaitingForConnection ? "İnternet bekleniyor" : "Hata",
        _ => Format.Status(Task),
    };

    /// <summary>Hatanın nedeni ya da o an yapılan iş ("Görüntü ve ses birleştiriliyor…" gibi).</summary>
    public string NoteText => Task.Status switch
    {
        DownloadStatus.Failed => Task.WaitingForConnection ? "Bağlantı kesildi; gelince kendiliğinden sürecek." : Task.Error ?? "",
        DownloadStatus.Downloading or DownloadStatus.Probing => Task.Phase ?? "",
        _ => "",
    };
    public string? NoteTip => NoteText.Length > 0 ? NoteText : null;
    public string AddedText => Task.AddedAt.ToString("dd.MM.yyyy HH:mm");

    public void Refresh()
    {
        // Bitmiş ya da duraklatılmış indirmeler değişmez: her saniye yeniden çizmeye gerek yok.
        var now = (Task.Status, Task.Downloaded, Task.TotalSize, (long)Task.Speed, Task.ActiveConnections, Task.Phase, Task.DisplayName, Task.WaitingForConnection);
        if (now == _last) return;
        _last = now;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
