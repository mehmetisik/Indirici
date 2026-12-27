using System.Net.NetworkInformation;
using System.Text.Json;

namespace Indirici.Core;

/// <summary>İndirme listesini, sırayı ve aynı anda çalışan indirme sayısını yönetir.</summary>
public sealed class DownloadManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private readonly HttpClient _http = HttpProbe.CreateHttpClient();
    private readonly List<DownloadTask> _tasks = [];
    private readonly object _lock = new();
    private readonly object _saveLock = new();
    private readonly string _stateFile;

    public DownloadManager(string stateFile)
    {
        _stateFile = stateFile;
        _connectionTimer = new Timer(_ => CheckConnections());
        // Windows ağın geldiğini bildirince sıradaki denetim beklenmez.
        NetworkChange.NetworkAddressChanged += (_, _) =>
        {
            if (Tasks.Any(t => t.WaitingForConnection)) _connectionTimer.Change(TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
        };
    }

    public int MaxConcurrent { get; set; } = 3;

    /// <summary>Video indirmelerinde en fazla bu yükseklik (0: en yüksek). Yeni ve yeniden yüklenen işlere uygulanır.</summary>
    public int MaxVideoHeight { get; set; } = 1080;

    /// <summary>YouTube oturumsuz isteği engellerse tarayıcıdaki oturum kullanılsın mı? Varsayılan kapalı; kullanıcı riskleri görerek açar.</summary>
    public bool YouTubeSession { get; set; }

    public HttpClient Http => _http;

    /// <summary>Akış/YouTube indirmeleri için yt-dlp ve ffmpeg. Atanmazsa yalnız doğrudan dosyalar indirilir.</summary>
    public ToolManager? Tools { get; set; }

    /// <summary>
    /// Çerez gibi gizli başlıkları diske yazmadan önce şifrelemek için (Windows'ta DPAPI).
    /// Atanmazsa başlıklar hiç kaydedilmez: yeniden açılışta oturum gerektiren indirmeler devam edemeyebilir.
    /// </summary>
    public Func<string, string>? ProtectSecret { get; set; }
    public Func<string, string>? UnprotectSecret { get; set; }

    public event Action<DownloadTask>? TaskAdded;
    public event Action<DownloadTask>? TaskRemoved;
    public event Action<DownloadTask>? TaskChanged;

    public IReadOnlyList<DownloadTask> Tasks
    {
        get { lock (_lock) return _tasks.ToList(); }
    }

    public DownloadTask Add(
        string url,
        string folder,
        int segments = 8,
        IReadOnlyDictionary<string, string>? headers = null,
        string? suggestedName = null,
        bool start = true)
    {
        var task = new HttpDownloadTask(_http, url, folder, segments, headers, suggestedName: suggestedName);
        return Enqueue(task, start);
    }

    /// <summary>HLS/DASH akışı, YouTube ya da yt-dlp'nin tanıdığı bir sayfa.</summary>
    public DownloadTask AddStream(
        string url,
        string folder,
        int segments = 8,
        IReadOnlyDictionary<string, string>? headers = null,
        string? suggestedName = null,
        bool start = true)
    {
        var tools = Tools ?? throw new InvalidOperationException("Akış indirme desteği etkin değil.");
        var task = new StreamDownloadTask(_http, tools, url, folder, segments, headers, suggestedName: suggestedName);
        return Enqueue(task, start);
    }

    /// <summary>HLS (.m3u8) akışı: kendi motorumuzla indirilir, yalnız birleştirmede ffmpeg kullanılır.</summary>
    public DownloadTask AddHls(
        string url,
        string folder,
        int segments = 8,
        IReadOnlyDictionary<string, string>? headers = null,
        string? suggestedName = null,
        bool start = true)
    {
        var tools = Tools ?? throw new InvalidOperationException("Akış indirme desteği etkin değil.");
        var task = new HlsDownloadTask(_http, tools, url, folder, segments, headers, suggestedName: suggestedName);
        return Enqueue(task, start);
    }

    private DownloadTask Enqueue(DownloadTask task, bool start)
    {
        task.SetStatus(start ? DownloadStatus.Queued : DownloadStatus.Paused, raise: false);
        Attach(task);
        Save();
        Pump();
        return task;
    }

    public void Resume(DownloadTask task)
    {
        if (task.Status is DownloadStatus.Paused or DownloadStatus.Failed)
        {
            lock (_lock) StopWaiting(task);
            task.SetStatus(DownloadStatus.Queued);
            Pump();
        }
    }

    public async Task PauseAsync(DownloadTask task)
    {
        bool waited;
        lock (_lock)
        {
            waited = task.WaitingForConnection;
            StopWaiting(task);
        }
        if (waited)
        {
            task.SetStatus(DownloadStatus.Paused);
            return;
        }
        if (task.Status == DownloadStatus.Queued)
            task.SetStatus(DownloadStatus.Paused);
        else
            await task.PauseAsync();
    }

    public async Task RemoveAsync(DownloadTask task, bool deleteCompletedFile = false)
    {
        lock (_lock)
        {
            if (!_tasks.Remove(task)) return;
            StopWaiting(task);
        }
        task.StatusChanged -= OnStatusChanged;
        await task.PauseAsync();

        if (task.Status == DownloadStatus.Completed)
        {
            if (deleteCompletedFile && task.FilePath is { } path)
                try { File.Delete(path); } catch { }
        }
        else
        {
            task.DeleteTemporaryFiles();
        }

        TaskRemoved?.Invoke(task);
        Save();
        Pump();
    }

    /// <summary>Uygulama kapanırken: her şeyi duraklat ve listeyi kaydet.</summary>
    public async Task ShutdownAsync()
    {
        _closing = true;
        var tasks = Tasks;
        lock (_lock)
        {
            foreach (var t in tasks.Where(t => t.WaitingForConnection))
            {
                StopWaiting(t);
                t.SetStatus(DownloadStatus.Paused, raise: false);
            }
        }
        // Önce sıradakileri durdur ki çalışanlar duraklarken yenileri başlamasın.
        foreach (var t in tasks.Where(t => t.Status == DownloadStatus.Queued))
            t.SetStatus(DownloadStatus.Paused, raise: false);
        await Task.WhenAll(tasks.Select(t => t.PauseAsync()));
        Save();
    }

    private void Attach(DownloadTask task)
    {
        if (task.Kind != DownloadKind.Http) task.MaxHeight = MaxVideoHeight;
        if (task is StreamDownloadTask stream) stream.YouTubeSessionAllowed = () => YouTubeSession;
        task.StatusChanged += OnStatusChanged;
        lock (_lock) _tasks.Add(task);
        TaskAdded?.Invoke(task);
    }

    private void OnStatusChanged(DownloadTask task)
    {
        if (task.Status == DownloadStatus.Failed) WaitForConnection(task);
        TaskChanged?.Invoke(task);
        if (task.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Paused)
        {
            Save();
            Pump();
        }
    }

    private void Pump()
    {
        var toStart = new List<DownloadTask>();
        lock (_lock)
        {
            int running = _tasks.Count(t => t.Status is DownloadStatus.Probing or DownloadStatus.Downloading);
            foreach (var t in _tasks)
            {
                if (running >= MaxConcurrent) break;
                if (t.Status != DownloadStatus.Queued) continue;
                // Durum kilit içinde değişir ki eşzamanlı Pump çağrıları aynı işi iki kez başlatmasın.
                t.SetStatus(DownloadStatus.Probing, raise: false);
                toStart.Add(t);
                running++;
            }
        }
        foreach (var t in toStart)
        {
            t.Start();
            TaskChanged?.Invoke(t);
        }
    }

    // ---- İnternet kesilince bekleme, gelince sürdürme ----

    private const int MaxFruitlessRetries = 5;
    private static readonly TimeSpan MaxWait = TimeSpan.FromHours(12);

    private readonly Timer _connectionTimer;
    private int _checking;
    private volatile bool _closing;

    /// <summary>_lock altında çağrılır. Kullanıcı araya girdi ya da iş bitti: sayaçlar sıfırlanır.</summary>
    private static void StopWaiting(DownloadTask task)
    {
        task.WaitingForConnection = false;
        task.WaitingSince = default;
        task.ConnectionRetries = 0;
        task.BytesAtRetry = 0;
    }

    /// <summary>
    /// Bağlantı koptuğu için duran indirme beklemeye alınır. Yanlış yazılmış ya da kapanmış bir site boşuna
    /// beklenmez: ya daha önce veri gelmiş, ya Windows "internet yok" diyor, ya da başka indirmeler de bekliyor olmalı.
    /// </summary>
    private void WaitForConnection(DownloadTask task)
    {
        if (_closing || !task.LostConnection) return;
        // Windows'a sormak birkaç milisaniye sürebilir: kilidin dışında.
        bool offline = task.Downloaded == 0 && !Connection.WindowsSaysOnline();
        lock (_lock)
        {
            if (!_tasks.Contains(task)) return;
            if (task.Downloaded > task.BytesAtRetry)
            {
                task.ConnectionRetries = 0; // arada ilerlemiş: yeni bir kesinti
                task.WaitingSince = default;
            }
            if (task.ConnectionRetries >= MaxFruitlessRetries) return;
            if (task.Downloaded == 0 && !offline && task.ConnectionRetries == 0 && !_tasks.Any(t => t.WaitingForConnection)) return;
            if (task.WaitingSince == default) task.WaitingSince = DateTime.UtcNow;
            task.WaitingForConnection = true;
        }
        ScheduleCheck();
    }

    /// <summary>15 saniyede bir; kesinti 10 dakikayı geçerse dakikada bir. Bekleyen yoksa hiç çalışmaz.</summary>
    private void ScheduleCheck()
    {
        var waiting = Tasks.Where(t => t.WaitingForConnection).ToList();
        if (waiting.Count == 0 || _closing) return;
        bool recent = waiting.Any(t => DateTime.UtcNow - t.WaitingSince < TimeSpan.FromMinutes(10));
        _connectionTimer.Change(TimeSpan.FromSeconds(recent ? 15 : 60), Timeout.InfiniteTimeSpan);
    }

    private async void CheckConnections()
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1) return;
        try
        {
            var waiting = Tasks.Where(t => t.WaitingForConnection).ToList();
            if (waiting.Count == 0) return;
            bool online = Connection.WindowsSaysOnline();
            foreach (var group in waiting.GroupBy(t => new Uri(t.Url).GetLeftPart(UriPartial.Authority)))
            {
                // Windows "yok" dese de denenir: yerel ağdaki bir sunucu ya da yanılan bir denetim olabilir.
                bool reached = await Connection.CanReachAsync(_http, group.Key + "/");
                foreach (var task in group) ContinueOrGiveUp(task, reached, online);
            }
        }
        catch
        {
            // Sıradaki denetimde yeniden denenir.
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
            ScheduleCheck();
        }
        Pump();
    }

    private void ContinueOrGiveUp(DownloadTask task, bool reached, bool online)
    {
        lock (_lock)
        {
            if (!task.WaitingForConnection) return; // bu arada kullanıcı durdurdu ya da kaldırdı
            var waited = DateTime.UtcNow - task.WaitingSince;
            // İnternet varken yalnız o sunucu yarım saattir yanıt vermiyorsa sunucu kapalıdır.
            bool giveUp = !reached && (waited > MaxWait || online && waited > TimeSpan.FromMinutes(30));
            if (!reached && !giveUp) return;
            task.WaitingForConnection = false;
            if (reached)
            {
                task.ConnectionRetries++;
                task.BytesAtRetry = task.Downloaded;
                task.SetStatus(DownloadStatus.Queued, raise: false);
            }
        }
        TaskChanged?.Invoke(task);
    }

    // ---- Kalıcılık ----

    private sealed class SavedTask
    {
        public Guid Id { get; set; }
        public DownloadKind Kind { get; set; }
        public string Url { get; set; } = "";
        public string? SuggestedName { get; set; }
        public string Folder { get; set; } = "";
        public string? FileName { get; set; }
        public int Segments { get; set; }
        /// <summary>Şifrelenmiş başlıklar (JSON sözlük).</summary>
        public string? ProtectedHeaders { get; set; }
        public DownloadStatus Status { get; set; }
        public long TotalSize { get; set; }
        public long Downloaded { get; set; }
        public string? Error { get; set; }
        public DateTime AddedAt { get; set; }
    }

    public void Load()
    {
        List<SavedTask>? saved;
        try
        {
            if (!File.Exists(_stateFile)) return;
            saved = JsonSerializer.Deserialize<List<SavedTask>>(File.ReadAllText(_stateFile), JsonOptions);
        }
        catch
        {
            return;
        }
        if (saved is null) return;

        foreach (var s in saved)
        {
            var headers = ReadHeaders(s.ProtectedHeaders);
            DownloadTask task;
            if (s.Kind == DownloadKind.Stream)
            {
                if (Tools is null) continue;
                task = new StreamDownloadTask(_http, Tools, s.Url, s.Folder, s.Segments, headers, s.FileName, s.Id, s.SuggestedName);
            }
            else if (s.Kind == DownloadKind.Hls)
            {
                if (Tools is null) continue;
                task = new HlsDownloadTask(_http, Tools, s.Url, s.Folder, s.Segments, headers, s.FileName, s.Id, s.SuggestedName);
            }
            else
            {
                task = new HttpDownloadTask(_http, s.Url, s.Folder, s.Segments, headers, s.FileName, s.Id, s.SuggestedName);
            }
            task.AddedAt = s.AddedAt;
            // Yarıda kalanlar "duraklatıldı" olarak açılır; kullanıcı devam ettirir.
            var status = s.Status is DownloadStatus.Completed or DownloadStatus.Failed
                ? s.Status
                : DownloadStatus.Paused;
            task.Restore(status, s.TotalSize, s.Downloaded, s.Error);
            Attach(task);
        }
    }

    private string? WriteHeaders(DownloadTask task)
    {
        // Bitmiş indirmelerin oturum bilgisini saklamaya gerek yok.
        if (task.Headers.Count == 0 || ProtectSecret is null || task.Status == DownloadStatus.Completed)
            return null;
        // İzin geri alındıysa YouTube oturumu diskte şifreli de olsa durmasın.
        if (!YouTubeSession && task is StreamDownloadTask { IsYouTube: true }) return null;
        try { return ProtectSecret(JsonSerializer.Serialize(task.Headers)); }
        catch { return null; }
    }

    private Dictionary<string, string>? ReadHeaders(string? protectedHeaders)
    {
        if (protectedHeaders is null || UnprotectSecret is null) return null;
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(UnprotectSecret(protectedHeaders)); }
        catch { return null; }
    }

    public void Save()
    {
        var snapshot = Tasks.Select(t => new SavedTask
        {
            Id = t.Id,
            Kind = t.Kind,
            Url = t.Url,
            SuggestedName = t.SuggestedName,
            Folder = t.Folder,
            FileName = t.FileName,
            Segments = t.MaxSegments,
            ProtectedHeaders = WriteHeaders(t),
            // Beklerken program kapanırsa hata değil, durdurulmuş sayılır.
            Status = t.WaitingForConnection ? DownloadStatus.Paused : t.Status,
            TotalSize = t.TotalSize,
            Downloaded = t.Downloaded,
            Error = t.Error,
            AddedAt = t.AddedAt,
        }).ToList();

        try
        {
            lock (_saveLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
                var tmp = _stateFile + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOptions));
                File.Move(tmp, _stateFile, overwrite: true);
            }
        }
        catch
        {
            // Kayıt başarısız olursa indirmeler etkilenmez.
        }
    }
}
