using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Indirici.Core;

/// <summary>
/// Kendi HLS (.m3u8) motorumuz — film sitelerindeki akışlar için.
///  • Liste adına/türüne değil içeriğine bakar (".jpg" kılığındaki listeler, "bitti" işareti olmayan listeler).
///  • Parçaları paralel indirir, sırayla TEK bir geçici dosyaya yazar (indirme klasöründe dosya yağmuru olmaz).
///  • AES-128 şifresini .NET ile çözer (işlemcinin donanım desteğiyle, çok hafif).
///  • Parçaların başına eklenmiş sahte resim başlıklarını ayıklar.
///  • Duraklatınca/kapanınca kaldığı parçadan devam eder.
///  • Sonda ffmpeg yalnız kapsayıcıyı MP4'e çevirir (-c copy, yeniden kodlama yok).
/// </summary>
public sealed class HlsDownloadTask : DownloadTask
{
    private const int MaxRetries = 6;
    private static readonly TimeSpan SegmentTimeout = TimeSpan.FromSeconds(60);
    private static readonly Regex DrmInMaster = new("#EXT-X-SESSION-KEY:[^\\n]*(METHOD=SAMPLE-AES|KEYFORMAT=\"(?!identity\")[^\"]*\")");

    private readonly HttpClient _http;
    private readonly ToolManager _tools;
    private readonly Dictionary<Uri, byte[]> _keys = [];
    private readonly SemaphoreSlim _keyLock = new(1, 1);
    private State _state = new();
    private long _fetchedBytes;
    private long _lastBytes;
    private long _lastTicks;
    private int _parallel;

    /// <summary>Kaldığı yerden devam için diske yazılan durum.</summary>
    private sealed class State
    {
        public string? VideoUrl { get; set; }
        public string? AudioUrl { get; set; }
        public TrackState Video { get; set; } = new();
        public TrackState Audio { get; set; } = new();
    }

    private sealed class TrackState
    {
        public int SegmentCount { get; set; }
        public int Written { get; set; }
        public long Bytes { get; set; }
    }

    public HlsDownloadTask(
        HttpClient http,
        ToolManager tools,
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
        _tools = tools;
    }

    public override DownloadKind Kind => DownloadKind.Hls;

    private string TempDir => Path.Combine(Path.GetDirectoryName(_tools.ToolsDir)!, "temp", Id.ToString("N"));
    private string StatePath => Path.Combine(TempDir, "durum.json");

    protected override async Task RunAsync(CancellationToken ct)
    {
        Error = null;
        LostConnection = false;
        Speed = 0;
        Status = DownloadStatus.Probing;
        try
        {
            Phase = "Araçlar denetleniyor…";
            await _tools.EnsureAsync(needDeno: false, p => Phase = p, ct, needYtDlp: false);

            Phase = "Oynatma listesi alınıyor…";
            var (video, audio) = await ResolveTracksAsync(ct);

            Directory.CreateDirectory(Folder);
            Directory.CreateDirectory(TempDir);
            if (FileName is null)
            {
                var name = SuggestedName ?? FileNameHelper.FromUrl(Url);
                if (!name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) name = Path.ChangeExtension(name, null) + ".mp4";
                FileName = FileNameHelper.MakeUnique(Folder, FileNameHelper.Sanitize(name));
            }
            LoadOrResetState(video, audio);

            _lastBytes = _fetchedBytes = 0;
            _lastTicks = Stopwatch.GetTimestamp();
            _parallel = MaxSegments;
            Status = DownloadStatus.Downloading;
            Phase = null;

            using (new Timer(_ => UpdateSpeed(), null, 500, 500))
            {
                await DownloadTrackAsync(video, Path.Combine(TempDir, VideoPart(video)), _state.Video, ct);
                if (audio is not null)
                {
                    Phase = "Ses indiriliyor";
                    await DownloadTrackAsync(audio, Path.Combine(TempDir, AudioPart(audio)), _state.Audio, ct);
                }
            }

            Speed = 0;
            Interlocked.Exchange(ref _activeConnections, 0);
            Phase = "MP4'e dönüştürülüyor…";
            await RemuxAsync(video, audio, ct);

            TotalSize = new FileInfo(FilePath!).Length;
            Interlocked.Exchange(ref _downloaded, TotalSize);
            Phase = null;
            TryDeleteDir(TempDir);
            Status = DownloadStatus.Completed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SaveState();
            Speed = 0;
            Phase = null;
            Interlocked.Exchange(ref _activeConnections, 0);
            Status = DownloadStatus.Paused;
        }
        catch (Exception ex)
        {
            SaveState();
            Speed = 0;
            Phase = null;
            Interlocked.Exchange(ref _activeConnections, 0);
            Error = Describe(ex);
            LastException = ex;
            LostConnection = Connection.IsLost(ex);
            Status = DownloadStatus.Failed;
        }
    }

    // ---- Liste çözümleme ----

    private async Task<(HlsMediaPlaylist Video, HlsMediaPlaylist? Audio)> ResolveTracksAsync(CancellationToken ct)
    {
        var uri = new Uri(Url);
        var text = await GetTextAsync(uri, ct);
        if (!HlsParser.IsPlaylist(text))
            throw new InvalidDataException("Bu bağlantı bir HLS oynatma listesi değil.");

        Uri videoUri = uri;
        Uri? audioUri = null;
        string videoText = text;
        if (HlsParser.IsMaster(text))
        {
            if (DrmInMaster.IsMatch(text)) throw new DrmException();
            var (variants, renditions) = HlsParser.ParseMaster(text, uri);
            if (variants.Count == 0) throw new InvalidDataException("Oynatma listesinde video bulunamadı.");
            var best = HlsParser.Best(variants, MaxHeight);
            videoUri = best.Uri;
            if (best.AudioGroup is { } group)
            {
                var audios = renditions.Where(r => r.Type == "AUDIO" && r.GroupId == group && r.Uri is not null).ToList();
                audioUri = (audios.FirstOrDefault(r => r.IsDefault) ?? audios.FirstOrDefault())?.Uri;
            }
            videoText = await GetTextAsync(videoUri, ct);
        }

        var video = HlsParser.ParseMedia(videoText, videoUri);
        if (video.Drm) throw new DrmException();
        if (video.Segments.Count == 0) throw new InvalidDataException("Oynatma listesi boş.");
        _videoUri = videoUri;

        HlsMediaPlaylist? audio = null;
        if (audioUri is not null)
        {
            audio = HlsParser.ParseMedia(await GetTextAsync(audioUri, ct), audioUri);
            if (audio.Drm) throw new DrmException();
            if (audio.Segments.Count == 0) audio = null;
            _audioUri = audio is null ? null : audioUri;
        }
        return (video, audio);
    }

    private Uri? _videoUri, _audioUri;

    private static string VideoPart(HlsMediaPlaylist p) => p.Maps.Count > 0 ? "video.mp4.part" : "video.ts.part";
    private static string AudioPart(HlsMediaPlaylist p) => p.Maps.Count > 0 ? "audio.mp4.part" : "audio.ts.part";

    private void LoadOrResetState(HlsMediaPlaylist video, HlsMediaPlaylist? audio)
    {
        State? saved = null;
        try
        {
            if (File.Exists(StatePath)) saved = JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath));
        }
        catch
        {
        }

        // Aynı liste ve aynı parça sayısıysa devam; değilse baştan.
        if (saved is not null
            && saved.VideoUrl == _videoUri?.ToString() && saved.AudioUrl == _audioUri?.ToString()
            && saved.Video.SegmentCount == video.Segments.Count
            && saved.Audio.SegmentCount == (audio?.Segments.Count ?? 0))
        {
            _state = saved;
        }
        else
        {
            foreach (var f in Directory.EnumerateFiles(TempDir, "*.part")) File.Delete(f);
            _state = new State
            {
                VideoUrl = _videoUri?.ToString(),
                AudioUrl = _audioUri?.ToString(),
                Video = new TrackState { SegmentCount = video.Segments.Count },
                Audio = new TrackState { SegmentCount = audio?.Segments.Count ?? 0 },
            };
        }
        Interlocked.Exchange(ref _downloaded, _state.Video.Bytes + _state.Audio.Bytes);
        UpdateEstimate();
        SaveState();
    }

    // ---- İndirme ----

    /// <summary>
    /// Parçalar paralel indirilir ama dosyaya SIRAYLA yazılır: tamamlanıp sırası gelmeyenler bellekte bekler.
    /// Bekleme penceresi sınırlı olduğu için bellek kullanımı da sınırlı kalır.
    /// </summary>
    private async Task DownloadTrackAsync(HlsMediaPlaylist playlist, string partPath, TrackState track, CancellationToken ct)
    {
        var segments = playlist.Segments;
        await using var file = new FileStream(partPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true);
        file.SetLength(track.Bytes);
        file.Position = track.Bytes;

        int next = track.Written;
        int issued = next;
        int lastMap = next > 0 ? segments[next - 1].MapIndex : -1;
        var pending = new Dictionary<int, Task<byte[]>>();
        long lastSave = Environment.TickCount64;

        try
        {
            while (next < segments.Count)
            {
                int window = _parallel * 3;
                while (issued < segments.Count && issued - next < window && pending.Values.Count(t => !t.IsCompleted) < _parallel)
                {
                    pending[issued] = FetchSegmentAsync(playlist, segments[issued], ct);
                    issued++;
                }
                Interlocked.Exchange(ref _activeConnections, pending.Values.Count(t => !t.IsCompleted));

                var head = pending[next];
                if (!head.IsCompleted)
                {
                    await Task.WhenAny(pending.Values);
                    continue;
                }

                var data = await head; // hata varsa burada fırlar
                pending.Remove(next);

                // fMP4 akışlarında başlangıç bölümü (EXT-X-MAP) ilk parçadan önce bir kez yazılır.
                var seg = segments[next];
                if (seg.MapIndex >= 0 && seg.MapIndex != lastMap)
                {
                    var map = playlist.Maps[seg.MapIndex];
                    var init = await FetchWithRetryAsync(map.Uri, map.RangeStart, map.RangeLength, ct);
                    await file.WriteAsync(init, ct);
                    lastMap = seg.MapIndex;
                }

                await file.WriteAsync(data, ct);
                next++;
                track.Written = next;
                track.Bytes = file.Position;
                Interlocked.Add(ref _downloaded, data.Length);
                UpdateEstimate();

                if (Environment.TickCount64 - lastSave > 2000)
                {
                    await file.FlushAsync(ct);
                    SaveState();
                    lastSave = Environment.TickCount64;
                    EnsureSpace();
                }
            }
            await file.FlushAsync(ct);
            SaveState();
        }
        finally
        {
            // Yarım kalan istekler: sonuçlarını bekleme, hatalarını gözlemlenmiş say.
            foreach (var t in pending.Values) _ = t.ContinueWith(x => _ = x.Exception, TaskScheduler.Default);
        }
    }

    private async Task<byte[]> FetchSegmentAsync(HlsMediaPlaylist playlist, HlsSegment seg, CancellationToken ct)
    {
        var data = await FetchWithRetryAsync(seg.Uri, seg.RangeStart, seg.RangeLength, ct);
        if (seg.Key is { } key)
            data = await DecryptAsync(data, key, seg.Sequence, ct);
        if (playlist.Maps.Count == 0)
            data = StripFakeHeader(data);
        return data;
    }

    private async Task<byte[]> FetchWithRetryAsync(Uri uri, long? rangeStart, long? rangeLength, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                HttpProbe.ApplyHeaders(request, Headers);
                if (rangeStart is { } start && rangeLength is { } len)
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, start + len - 1);

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(SegmentTimeout);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                Interlocked.Add(ref _fetchedBytes, bytes.Length);
                return bytes;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < MaxRetries && IsTransient(ex))
            {
                // Sunucu "çok fazla istek" diyorsa paralel bağlantıyı azalt.
                if (ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable })
                    _parallel = Math.Max(2, _parallel - 1);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(20, Math.Pow(2, attempt - 1))), ct);
            }
        }
    }

    private async Task<string> GetTextAsync(Uri uri, CancellationToken ct) =>
        Encoding.UTF8.GetString(await FetchWithRetryAsync(uri, null, null, ct));

    private async Task<byte[]> DecryptAsync(byte[] data, HlsKey key, long sequence, CancellationToken ct)
    {
        byte[] keyBytes;
        await _keyLock.WaitAsync(ct);
        try
        {
            if (!_keys.TryGetValue(key.Uri, out keyBytes!))
            {
                keyBytes = await FetchWithRetryAsync(key.Uri, null, null, ct);
                if (keyBytes.Length != 16) throw new InvalidDataException("Şifre anahtarı geçersiz.");
                _keys[key.Uri] = keyBytes;
            }
        }
        finally
        {
            _keyLock.Release();
        }

        var iv = key.Iv ?? SequenceIv(sequence);
        using var aes = Aes.Create();
        aes.Key = keyBytes;
        try
        {
            return aes.DecryptCbc(data, iv, PaddingMode.PKCS7);
        }
        catch (CryptographicException)
        {
            return aes.DecryptCbc(data, iv, PaddingMode.None);
        }
    }

    private static byte[] SequenceIv(long sequence)
    {
        var iv = new byte[16];
        for (int i = 15; i >= 8 && sequence != 0; i--, sequence >>= 8) iv[i] = (byte)(sequence & 0xFF);
        return iv;
    }

    /// <summary>
    /// MPEG-TS paketleri 188 baytlık ve 0x47 ile başlar. Bazı siteler parçanın başına sahte bir PNG/JPEG
    /// başlığı ekler; ilk gerçek paketi bulup öncesini atarız.
    /// </summary>
    internal static byte[] StripFakeHeader(byte[] data)
    {
        if (data.Length < 188 * 3 || data[0] == 0x47 && data[188] == 0x47) return data;
        int limit = Math.Min(data.Length - 188 * 2, 64 * 1024);
        for (int i = 1; i < limit; i++)
        {
            if (data[i] == 0x47 && data[i + 188] == 0x47 && data[i + 376] == 0x47)
                return data[i..];
        }
        return data;
    }

    // ---- Birleştirme ----

    private async Task RemuxAsync(HlsMediaPlaylist video, HlsMediaPlaylist? audio, CancellationToken ct)
    {
        var output = Path.Combine(TempDir, "cikti.mp4");
        var inputs = new List<string> { Path.Combine(TempDir, VideoPart(video)) };
        if (audio is not null) inputs.Add(Path.Combine(TempDir, AudioPart(audio)));
        // Ayrı ses izi varsa sesi ondan al (görüntü listesindeki olası ses yinelenmesin).
        string[] maps = ["0:v?", audio is null ? "0:a?" : "1:a?"];
        await FfmpegRunner.RemuxAsync(_tools, inputs, output, genPts: true, ct, maps);

        var target = FilePath!;
        if (File.Exists(target))
        {
            FileName = FileNameHelper.MakeUnique(Folder, FileName!, considerPartFiles: false);
            target = FilePath!;
        }
        File.Move(output, target);
    }

    // ---- Yardımcılar ----

    private void UpdateEstimate()
    {
        // Toplam boyut bilinmez: şimdiye kadar yazılan parçaların ortalamasından tahmin edilir.
        int written = _state.Video.Written + _state.Audio.Written;
        int count = _state.Video.SegmentCount + _state.Audio.SegmentCount;
        if (written > 0 && count > 0)
            TotalSize = (long)((_state.Video.Bytes + _state.Audio.Bytes) / (double)written * count);
    }

    /// <summary>
    /// Boyut baştan bilinmez; tahmin oturunca (20 parça) disk dolmadan durulur. Kalan kısım ve sonda MP4'e
    /// çevrilirken oluşan ikinci kopya kadar yer gerekir.
    /// </summary>
    private void EnsureSpace()
    {
        if (_state.Video.Written + _state.Audio.Written < 20 || TotalSize <= 0) return;
        DiskSpace.Ensure(TempDir, TotalSize - Downloaded + TotalSize);
        if (!DiskSpace.SameDrive(TempDir, Folder)) DiskSpace.Ensure(Folder, TotalSize);
    }

    private void UpdateSpeed()
    {
        long now = Stopwatch.GetTimestamp();
        long bytes = Interlocked.Read(ref _fetchedBytes);
        double seconds = (now - _lastTicks) / (double)Stopwatch.Frequency;
        if (seconds <= 0) return;
        double instant = Math.Max(0, (bytes - _lastBytes) / seconds);
        _lastBytes = bytes;
        _lastTicks = now;
        Speed = Speed == 0 ? instant : Speed * 0.7 + instant * 0.3;
    }

    private void SaveState()
    {
        try
        {
            if (!Directory.Exists(TempDir)) return;
            var tmp = StatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state));
            File.Move(tmp, StatePath, overwrite: true);
        }
        catch
        {
        }
    }

    private static bool IsTransient(Exception ex) => !DiskSpace.IsFull(ex) && ex switch
    {
        HttpRequestException h => h.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or >= HttpStatusCode.InternalServerError,
        IOException or TimeoutException or OperationCanceledException => true,
        _ => false,
    };

    private sealed class DrmException() : Exception("Bu video DRM ile korunuyor; indirilemez.");

    private static string Describe(Exception ex) => ex switch
    {
        DrmException or InvalidDataException or DiskFullException => ex.Message,
        IOException when DiskSpace.IsFull(ex) => DiskSpace.FullMessage,
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } =>
            "Erişim reddedildi (403). Sayfayı yenileyip videoyu tekrar oynatın, sonra yeniden deneyin.",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "Akış bulunamadı (404). Bağlantının süresi dolmuş olabilir.",
        HttpRequestException { StatusCode: { } code } => $"Sunucu hatası ({(int)code}).",
        HttpRequestException h => "Bağlantı hatası: " + h.Message,
        OperationCanceledException or TimeoutException => "Sunucu yanıt vermedi (zaman aşımı).",
        _ => ex.Message,
    };

    private static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    public override void DeleteTemporaryFiles() => TryDeleteDir(TempDir);
}
