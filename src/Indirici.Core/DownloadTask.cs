namespace Indirici.Core;

public enum DownloadKind
{
    /// <summary>Doğrudan dosya: çok bağlantılı HTTP motoru.</summary>
    Http,
    /// <summary>HLS/DASH akışı, YouTube ya da yt-dlp'nin tanıdığı bir sayfa.</summary>
    Stream,
    /// <summary>HLS akışı: kendi motorumuz (film siteleri).</summary>
    Hls,
}

/// <summary>Bir indirmenin ortak durumu: listede görünen her şey ve başlat/duraklat döngüsü.</summary>
public abstract class DownloadTask
{
    private readonly object _stateLock = new();
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private DownloadStatus _status = DownloadStatus.Paused;

    protected long _downloaded;
    protected int _activeConnections;

    protected DownloadTask(
        string url,
        string folder,
        int maxSegments,
        IReadOnlyDictionary<string, string>? headers,
        string? fileName,
        Guid? id,
        string? suggestedName)
    {
        Url = url;
        Folder = folder;
        MaxSegments = Math.Clamp(maxSegments, 1, 32);
        Headers = headers ?? new Dictionary<string, string>();
        FileName = string.IsNullOrWhiteSpace(fileName) ? null : FileNameHelper.Sanitize(fileName);
        SuggestedName = string.IsNullOrWhiteSpace(suggestedName) ? null : FileNameHelper.Sanitize(suggestedName);
        Id = id ?? Guid.NewGuid();
    }

    public abstract DownloadKind Kind { get; }

    /// <summary>Videolarda en fazla bu yükseklik (örn. 1080); 0 ise en yüksek kalite. Yalnız akış/video indirmelerinde.</summary>
    public int MaxHeight { get; set; }

    public Guid Id { get; }
    public string Url { get; }
    public string Folder { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }
    public int MaxSegments { get; }
    public DateTime AddedAt { get; internal set; } = DateTime.Now;

    /// <summary>Diskteki ad (kesinleşince). Kurucuya verilirse o dosyadan devam edilir.</summary>
    public string? FileName { get; protected set; }
    /// <summary>Tarayıcının önerdiği ad; çakışırsa "(1)" eklenir, hiçbir dosyanın üzerine yazılmaz.</summary>
    public string? SuggestedName { get; }
    public string DisplayName => FileName ?? SuggestedName ?? FileNameHelper.FromUrl(Url);
    public string? FilePath => FileName is null ? null : Path.Combine(Folder, FileName);

    /// <summary>Toplam boyut; bilinmiyorsa -1.</summary>
    public long TotalSize { get; protected set; } = -1;
    public long Downloaded => Interlocked.Read(ref _downloaded);
    /// <summary>Bayt/saniye.</summary>
    public double Speed { get; protected set; }
    public int ActiveConnections => Volatile.Read(ref _activeConnections);
    /// <summary>İndirme sırasında ek bilgi: "Birleştiriliyor", "Araçlar indiriliyor" gibi.</summary>
    public string? Phase { get; protected set; }
    public string? Error { get; protected set; }
    /// <summary>Hata ayıklama için son hatanın tamamı.</summary>
    public Exception? LastException { get; protected set; }

    /// <summary>Son hata bağlantının kesilmesinden mi? Status, Failed yapılmadan önce atanır.</summary>
    internal bool LostConnection { get; private protected set; }

    /// <summary>
    /// Bağlantı kesildi; yönetici gelmesini bekliyor ve indirmeyi kendisi sürdürecek. Bu sürede Status Failed'dır
    /// (sıradaki indirmenin yerini tutmaz). Yalnız DownloadManager değiştirir.
    /// </summary>
    public bool WaitingForConnection { get; internal set; }
    internal DateTime WaitingSince { get; set; }
    /// <summary>Hiç yeni veri gelmeden art arda kaç kez kendiliğinden sürdürüldü.</summary>
    internal int ConnectionRetries { get; set; }
    internal long BytesAtRetry { get; set; }

    public DownloadStatus Status
    {
        get => _status;
        protected set => SetStatus(value);
    }

    public event Action<DownloadTask>? StatusChanged;

    internal void SetStatus(DownloadStatus value, bool raise = true)
    {
        if (_status == value) return;
        _status = value;
        if (raise) StatusChanged?.Invoke(this);
    }

    /// <summary>Uygulama yeniden açıldığında kayıtlı durumu geri yükler.</summary>
    internal virtual void Restore(DownloadStatus status, long totalSize, long downloaded, string? error)
    {
        _status = status;
        TotalSize = totalSize;
        _downloaded = downloaded;
        Error = error;
    }

    public bool IsRunning
    {
        get { lock (_stateLock) return _runTask is { IsCompleted: false }; }
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (_status == DownloadStatus.Completed) return;
            if (_runTask is { IsCompleted: false } && _cts is { IsCancellationRequested: false }) return;

            // Önceki çalışma hâlâ kapanıyorsa (duraklat → hemen devam), onun bitmesini bekle.
            var previous = _runTask ?? Task.CompletedTask;
            var cts = new CancellationTokenSource();
            _cts = cts;
            _runTask = previous.ContinueWith(_ => RunAsync(cts.Token), TaskScheduler.Default).Unwrap();
        }
    }

    public Task PauseAsync()
    {
        lock (_stateLock)
        {
            _cts?.Cancel();
            return _runTask ?? Task.CompletedTask;
        }
    }

    /// <summary>İndirmeyi yürütür. Hiçbir zaman istisna fırlatmaz: sonucu Status'a yazar.</summary>
    protected abstract Task RunAsync(CancellationToken ct);

    /// <summary>Yarım kalmış geçici dosyaları siler.</summary>
    public abstract void DeleteTemporaryFiles();
}
