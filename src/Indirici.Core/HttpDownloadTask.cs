using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Indirici.Core;

/// <summary>
/// Tek bir dosyanın çok bağlantılı, devam ettirilebilir indirmesi.
/// Dosya parçalara bölünür; her bağlantı kendi parçasını dosyadaki doğru konuma yazar.
/// Bir bağlantı işini bitirince en büyük kalan parçayı ikiye bölüp yarısını devralır
/// (IDM'in "dinamik bölme" tekniği), böylece sona doğru da bütün bağlantılar çalışır.
/// </summary>
public sealed class HttpDownloadTask : DownloadTask
{
    public const string PartExtension = ".indirici";
    public const string MetaExtension = ".indirici.json";

    private const int BufferSize = 128 * 1024;
    // Bölme yalnızca kalan kısım bunun iki katından büyükse yapılır.
    // BufferSize'dan çok büyük olmalı: yazılmakta olan tampon yeni parçaya taşamaz.
    private const long MinSplitSize = 1024 * 1024;
    private const int MaxRetries = 6;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private static readonly object NameLock = new();

    private readonly HttpClient _http;
    private readonly object _segLock = new();
    private readonly object _metaFileLock = new();

    private DownloadMetadata? _meta;
    private bool _finished;
    private int _workerCount;
    private long _lastBytes;
    private long _lastTicks;

    public HttpDownloadTask(
        HttpClient http,
        string url,
        string folder,
        int maxSegments = 8,
        IReadOnlyDictionary<string, string>? headers = null,
        string? fileName = null,
        Guid? id = null,
        string? suggestedName = null)
        : base(url, folder, maxSegments, headers, fileName, id, suggestedName)
    {
        _http = http;
    }

    public override DownloadKind Kind => DownloadKind.Http;

    /// <summary>
    /// Yarım dosyalar burada tutulur (atanırsa). İndirme klasöründe 2 sn'de bir değişen dosyalar
    /// Gezgin'i ve virüs tarayıcıyı boşuna çalıştırır; bitince dosya tek hamlede klasöre taşınır.
    /// </summary>
    public static string? TempRoot { get; set; }

    private string? _partBase;

    /// <summary>Yarım dosyanın uzantısız yolu. Bir kez belirlenir, iş boyunca değişmez.</summary>
    private string? PartBase
    {
        get
        {
            if (_partBase is not null) return _partBase;
            if (FilePath is null) return null;
            // Eski sürümün klasörde bıraktığı yarım dosya varsa oradan devam edilir. Geçici klasör başka
            // bir sürücüdeyse de klasörde kalır (yoksa bitişte bütün dosya kopyalanırdı). Video parçaları zaten geçici
            // klasördedir; numaraları her çalıştırmada değiştiği için yerleri de değişirse kaldıkları yerden süremezler.
            if (TempRoot is null || File.Exists(FilePath + PartExtension) || !DiskSpace.SameDrive(Folder, TempRoot) || IsInside(Folder, TempRoot))
                return FilePath;
            return Path.Combine(TempRoot, "http-" + Id.ToString("N"));
        }
    }

    private string? PartPath => PartBase is { } b ? b + PartExtension : null;
    private string? MetaPath => PartBase is { } b ? b + MetaExtension : null;

    private static bool IsInside(string folder, string root) =>
        Path.GetFullPath(folder).StartsWith(Path.GetFullPath(root).TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase);

    public bool SupportsResume => _meta?.SupportsRange ?? false;

    /// <summary>
    /// Tek bir istekte en çok bu kadar bayt istenir (0: sınır yok). YouTube gibi sunucular büyük aralık
    /// isteklerini yavaşlatır; parça yine aynı bağlantıda, art arda küçük isteklerle indirilir.
    /// </summary>
    public long MaxRequestSize { get; init; }

    internal override void Restore(DownloadStatus status, long totalSize, long downloaded, string? error)
    {
        base.Restore(status, totalSize, downloaded, error);
        if (status == DownloadStatus.Completed) _finished = true;
    }

    /// <summary>Yarım kalmış .indirici ve .json dosyalarını siler.</summary>
    public override void DeleteTemporaryFiles()
    {
        lock (_metaFileLock)
        {
            _finished = true;
            TryDelete(PartPath);
            TryDelete(MetaPath);
        }
    }

    protected override async Task RunAsync(CancellationToken ct)
    {
        Error = null;
        LostConnection = false;
        Speed = 0;
        Status = DownloadStatus.Probing;
        SafeFileHandle? handle = null;
        try
        {
            await PrepareAsync(ct);

            handle = File.OpenHandle(PartPath!, FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.ReadWrite, FileOptions.Asynchronous);
            long reserved = RandomAccess.GetLength(handle);
            if (_meta!.TotalSize > 0 && reserved != _meta.TotalSize)
            {
                DiskSpace.Ensure(Path.GetDirectoryName(PartPath!)!, _meta.TotalSize - reserved);
                RandomAccess.SetLength(handle, _meta.TotalSize); // diskte yeri baştan ayır
            }

            _lastBytes = Downloaded;
            _lastTicks = Stopwatch.GetTimestamp();
            Status = DownloadStatus.Downloading;

            using (new Timer(_ => UpdateSpeed(), null, 500, 500))
            using (new Timer(_ => SaveMetaSafe(), null, 5000, 5000))
            {
                await DownloadAllAsync(handle, ct);
            }

            handle.Dispose();
            handle = null;
            FinishFile();
            Speed = 0;
            Status = DownloadStatus.Completed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            handle?.Dispose();
            SaveMetaSafe();
            Speed = 0;
            Status = DownloadStatus.Paused;
        }
        catch (Exception ex)
        {
            handle?.Dispose();
            SaveMetaSafe();
            Speed = 0;
            Error = DescribeError(ex);
            LastException = DiskSpace.IsFull(ex) ? new DiskFullException(DiskSpace.FullMessage) : ex;
            LostConnection = Connection.IsLost(ex);
            Status = DownloadStatus.Failed;
        }
    }

    private async Task PrepareAsync(CancellationToken ct)
    {
        ProbeResult probe;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                probe = await HttpProbe.ProbeAsync(_http, Url, Headers, ct);
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < 3 && IsTransient(ex))
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
            }
        }

        // Devam ettirme: önceki parçalar hâlâ geçerli mi?
        if (FileName is not null && File.Exists(MetaPath) && File.Exists(PartPath))
        {
            _partBase = PartBase;
            var meta = LoadMeta();
            if (meta is not null
                && probe.SupportsRange && meta.SupportsRange
                && meta.TotalSize == probe.TotalSize
                && (meta.ETag is null || probe.ETag is null || meta.ETag == probe.ETag))
            {
                _meta = meta;
                lock (_segLock)
                {
                    foreach (var s in meta.Segments) s.Active = false;
                    _downloaded = meta.Segments.Sum(s => s.Downloaded);
                }
                TotalSize = meta.TotalSize;
                lock (_metaFileLock) _finished = false;
                return;
            }
        }

        // Sıfırdan başla.
        Directory.CreateDirectory(Folder);
        lock (NameLock)
        {
            if (FileName is null)
            {
                // Uzantısı olan öneri tercih edilir; yoksa sunucunun bildirdiği ad.
                var name = SuggestedName is { } s && Path.HasExtension(s) ? s : probe.FileName;
                FileName = FileNameHelper.MakeUnique(Folder, name);
            }
            _partBase = PartBase;
            Directory.CreateDirectory(Path.GetDirectoryName(PartPath!)!);
            File.Create(PartPath!).Dispose();
        }
        TryDelete(MetaPath);

        _meta = new DownloadMetadata
        {
            Url = Url,
            TotalSize = probe.TotalSize,
            SupportsRange = probe.SupportsRange,
            ETag = probe.ETag,
            LastModified = probe.LastModified,
            Segments = CreateSegments(probe.TotalSize, probe.SupportsRange),
        };
        Interlocked.Exchange(ref _downloaded, 0);
        TotalSize = probe.TotalSize;
        lock (_metaFileLock) _finished = false;
        SaveMetaSafe();
    }

    private List<Segment> CreateSegments(long total, bool supportsRange)
    {
        if (total < 0) return [new Segment { Start = 0, End = -1 }];
        if (total == 0) return [];
        if (!supportsRange) return [new Segment { Start = 0, End = total - 1 }];

        int count = (int)Math.Clamp(total / MinSplitSize, 1, MaxSegments);
        long size = total / count;
        var list = new List<Segment>(count);
        for (int i = 0; i < count; i++)
        {
            long start = i * size;
            long end = i == count - 1 ? total - 1 : start + size - 1;
            list.Add(new Segment { Start = start, End = end });
        }
        return list;
    }

    private async Task DownloadAllAsync(SafeFileHandle handle, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int workers = _meta!.SupportsRange ? MaxSegments : 1;
        Volatile.Write(ref _workerCount, workers);
        var tasks = Enumerable.Range(0, workers).Select(_ => WorkerAsync(handle, linked)).ToArray();
        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {
            ct.ThrowIfCancellationRequested();
            // Bir bağlantı kalıcı hata verdiyse diğerleri iptal edildi: asıl hatayı göster.
            var real = tasks.Where(t => t.IsFaulted)
                .SelectMany(t => t.Exception!.InnerExceptions)
                .FirstOrDefault(e => e is not OperationCanceledException);
            if (real is not null) ExceptionDispatchInfo.Throw(real);
            throw;
        }

        lock (_segLock)
        {
            if (_meta.Segments.Any(s => !s.IsComplete))
                throw new IOException("İndirme tamamlanamadı.");
        }
    }

    private async Task WorkerAsync(SafeFileHandle handle, CancellationTokenSource linked)
    {
        try
        {
            while (true)
            {
                Segment? segment;
                lock (_segLock) segment = TakeNextSegment();
                if (segment is null) return;

                Interlocked.Increment(ref _activeConnections);
                try
                {
                    await DownloadSegmentWithRetryAsync(segment, handle, linked.Token);
                }
                catch (WorkerRetiredException)
                {
                    return;
                }
                finally
                {
                    Interlocked.Decrement(ref _activeConnections);
                    lock (_segLock) segment.Active = false;
                }
            }
        }
        catch
        {
            linked.Cancel();
            throw;
        }
    }

    /// <summary>_segLock altında çağrılır.</summary>
    private Segment? TakeNextSegment()
    {
        var segments = _meta!.Segments;
        foreach (var s in segments)
        {
            if (!s.Active && !s.IsComplete)
            {
                s.Active = true;
                return s;
            }
        }

        if (!_meta.SupportsRange) return null;

        // Dinamik bölme: en çok işi kalan aktif parçanın ikinci yarısını devral.
        Segment? biggest = null;
        foreach (var s in segments)
            if (s.Active && !s.IsComplete && (biggest is null || s.Remaining > biggest.Remaining))
                biggest = s;

        if (biggest is null || biggest.Remaining < 2 * MinSplitSize) return null;

        long mid = biggest.Position + biggest.Remaining / 2;
        var created = new Segment { Start = mid, End = biggest.End, Active = true };
        biggest.End = mid - 1;
        segments.Add(created);
        return created;
    }

    private async Task DownloadSegmentWithRetryAsync(Segment segment, SafeFileHandle handle, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await DownloadSegmentOnceAsync(segment, handle, ct);
                return;
            }
            catch (HttpRequestException ex) when (!ct.IsCancellationRequested && IsServerBusy(ex) && TryRetireWorker())
            {
                // Sunucu "çok fazla bağlantı" dedi: bu bağlantı çekilir, parçası diğerlerine kalır.
                throw new WorkerRetiredException();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < MaxRetries && IsTransient(ex))
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt - 1))), ct);
            }
        }
    }

    private async Task DownloadSegmentOnceAsync(Segment segment, SafeFileHandle handle, CancellationToken ct)
    {
        // Parça, istek boyu sınırlıysa art arda birkaç istekle tamamlanır.
        while (!await DownloadRequestAsync(segment, handle, ct))
        {
        }
    }

    /// <summary>Tek bir HTTP isteği. Parça bittiyse true, sınırlı istek bitti ama parça sürüyorsa false.</summary>
    private async Task<bool> DownloadRequestAsync(Segment segment, SafeFileHandle handle, CancellationToken ct)
    {
        bool ranged = _meta!.SupportsRange;
        long pos, end;
        lock (_segLock)
        {
            if (!ranged && segment.Downloaded > 0)
            {
                // Sunucu kaldığı yerden devam etmeyi desteklemiyor: bu parça baştan.
                Interlocked.Add(ref _downloaded, -segment.Downloaded);
                segment.Downloaded = 0;
            }
            pos = segment.Position;
            end = segment.End;
        }
        if (end >= 0 && pos > end) return true;

        long requestEnd = ranged && MaxRequestSize > 0 && end >= 0 ? Math.Min(end, pos + MaxRequestSize - 1) : end;
        using var request = new HttpRequestMessage(HttpMethod.Get, Url);
        HttpProbe.ApplyHeaders(request, Headers);
        if (ranged) request.Headers.Range = new RangeHeaderValue(pos, requestEnd);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (ranged && response.StatusCode != HttpStatusCode.PartialContent)
            throw new IOException("Sunucu parçalı indirme isteğini reddetti.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            bool streamEnded = false;
            while (!streamEnded)
            {
                // Ağdan gelen küçük parçalar (çoğu 16 KB) tamponda biriktirilir, diske toplu yazılır:
                // her küçük parça için ayrı bir disk yazması işlemciyi boşuna yorar.
                int filled = 0;
                while (filled < BufferSize)
                {
                    readCts.CancelAfter(ReadTimeout);
                    int n;
                    try
                    {
                        n = await stream.ReadAsync(buffer.AsMemory(filled, BufferSize - filled), readCts.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException("Sunucu veri göndermeyi kesti.");
                    }
                    if (n == 0)
                    {
                        streamEnded = true;
                        break;
                    }
                    filled += n;
                }
                if (filled == 0) break;

                int toWrite = filled;
                bool reachedEnd = false;
                lock (_segLock)
                {
                    // Parça başka bir bağlantı için bölünmüş olabilir: yalnız kendi sınırına kadar yaz.
                    if (segment.End >= 0)
                    {
                        long left = segment.End - pos + 1;
                        if (left <= 0) return true;
                        if (toWrite >= left)
                        {
                            toWrite = (int)left;
                            reachedEnd = true;
                        }
                    }
                }

                await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, toWrite), pos, ct);
                pos += toWrite;
                lock (_segLock) segment.Downloaded += toWrite;
                Interlocked.Add(ref _downloaded, toWrite);
                if (reachedEnd) return true;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        lock (_segLock)
        {
            if (segment.End < 0)
            {
                segment.Finished = true; // boyutu bilinmeyen akış bitti
                return true;
            }
            if (pos > segment.End) return true;
            if (ranged && requestEnd >= 0 && pos > requestEnd) return false; // sıradaki istek
            throw new IOException("Bağlantı beklenenden erken kapandı.");
        }
    }

    private void FinishFile()
    {
        lock (_metaFileLock)
        {
            _finished = true;
            // Yarım dosyanın yeri ad değişmeden önce alınır.
            var part = PartPath!;
            var meta = MetaPath;
            if (File.Exists(FilePath))
                FileName = FileNameHelper.MakeUnique(Folder, FileName!, considerPartFiles: false);
            File.Move(part, FilePath!);
            TryDelete(meta);
            _partBase = null;
        }
        if (TotalSize < 0) TotalSize = Downloaded;
    }

    private void UpdateSpeed()
    {
        long now = Stopwatch.GetTimestamp();
        long bytes = Downloaded;
        double seconds = (now - _lastTicks) / (double)Stopwatch.Frequency;
        if (seconds <= 0) return;
        double instant = Math.Max(0, (bytes - _lastBytes) / seconds);
        _lastBytes = bytes;
        _lastTicks = now;
        Speed = Speed == 0 ? instant : Speed * 0.7 + instant * 0.3;
    }

    private DownloadMetadata? LoadMeta()
    {
        try
        {
            return JsonSerializer.Deserialize<DownloadMetadata>(File.ReadAllText(MetaPath!), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private void SaveMetaSafe()
    {
        try
        {
            lock (_metaFileLock)
            {
                if (_finished || _meta is null || MetaPath is null) return;
                string json;
                lock (_segLock) json = JsonSerializer.Serialize(_meta, JsonOptions);
                var tmp = MetaPath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, MetaPath, overwrite: true);
            }
        }
        catch
        {
            // Bir sonraki kayıtta tekrar denenir.
        }
    }

    private sealed class WorkerRetiredException : Exception;

    private static bool IsServerBusy(HttpRequestException ex) =>
        ex.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;

    /// <summary>En az bir bağlantı her zaman çalışmaya devam eder.</summary>
    private bool TryRetireWorker()
    {
        while (true)
        {
            int count = Volatile.Read(ref _workerCount);
            if (count <= 1) return false;
            if (Interlocked.CompareExchange(ref _workerCount, count - 1, count) == count) return true;
        }
    }

    private static bool IsTransient(Exception ex) => !DiskSpace.IsFull(ex) && ex switch
    {
        HttpRequestException h => h.StatusCode is null
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or >= HttpStatusCode.InternalServerError,
        IOException or TimeoutException or OperationCanceledException => true,
        _ => false,
    };

    private static string DescribeError(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } =>
            "Erişim reddedildi (403). Bağlantının süresi dolmuş olabilir.",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "Dosya bulunamadı (404).",
        HttpRequestException { StatusCode: { } code } => $"Sunucu hatası ({(int)code}).",
        HttpRequestException h => $"Bağlantı hatası: {h.Message}",
        UnauthorizedAccessException => "Klasöre yazma izni yok.",
        IOException when DiskSpace.IsFull(ex) => DiskSpace.FullMessage,
        OperationCanceledException or TimeoutException => "Sunucu yanıt vermedi (zaman aşımı).",
        _ => ex.Message,
    };

    private static void TryDelete(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); } catch { }
    }
}
