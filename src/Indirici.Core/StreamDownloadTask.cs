using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Indirici.Core;

/// <summary>
/// YouTube, Instagram ve yt-dlp'nin tanıdığı binlerce site; DASH akışları.
///
/// IDM gibi çalışır: yt-dlp yalnız sayfayı çözüp videonun gerçek adreslerini bulur (-J). İndirmeyi
/// kendi çok bağlantılı motorumuz yapar, ffmpeg görüntüyle sesi yeniden kodlamadan birleştirir.
/// yt-dlp'nin Python'daki tek bağlantılı indirmesine göre hem çok daha hızlı hem işlemciye çok daha hafif.
///
/// Doğrudan adresi olmayan durumlarda (canlı yayın, parçalı akışlar) indirmeyi yine yt-dlp yapar.
/// DRM korumalı içerik (Widevine, PlayReady, FairPlay) indirilmez.
/// </summary>
public sealed class StreamDownloadTask : DownloadTask
{
    private const string ProgressTag = "[indirici]";
    private const string FileTag = "[indirici-dosya]";

    private const int MaxAttempts = 6;
    /// <summary>Çözülen adresler (YouTube'da ~6 saat geçerli) bu süreden eskiyse yeniden çözülür.</summary>
    private static readonly TimeSpan InfoMaxAge = TimeSpan.FromHours(3);
    /// <summary>İndirme sürerken bu kadar süre hiç çıktı gelmezse yt-dlp takılmış sayılır.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(90);

    private readonly HttpClient _http;
    private readonly ToolManager _tools;
    private string? _lastError;
    private int _fragments;
    private bool _stalled;
    private string? _diskProblem;
    private long _lastActivity;
    private StreamWriter? _log;

    public StreamDownloadTask(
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

    public override DownloadKind Kind => DownloadKind.Stream;

    public bool IsYouTube => UrlHelper.IsYouTube(Url);

    /// <summary>Çıktı dosyasının uzantısız adı. Yalnız ad önceden biliniyorsa dolu.</summary>
    private string? BaseName => FileName is null ? null : Path.GetFileNameWithoutExtension(FileName);

    /// <summary>Parçalar ve geçici dosyalar burada; İndirilenler klasörüne yalnız bitmiş video taşınır.</summary>
    private string TempDir => Path.Combine(Path.GetDirectoryName(_tools.ToolsDir)!, "temp", Id.ToString("N"));
    private string CookiePath => Path.Combine(TempDir, "cerezler.txt");
    private string InfoPath => Path.Combine(TempDir, "bilgi.json");
    /// <summary>Facebook oturum açıkken bambaşka bir sayfa verir ve yt-dlp onu bazen çözemez; herkese açık video oturumsuz da iner.</summary>
    private bool _withoutSession;

    /// <summary>Kullanıcı Seçenekler'de izin verdi mi? Çalışırken sorulur: izin geri alınınca bekleyen işler de oturumu kullanmaz.</summary>
    public Func<bool>? YouTubeSessionAllowed { get; set; }
    private bool _withYouTubeSession;

    protected override async Task RunAsync(CancellationToken ct)
    {
        Error = null;
        LostConnection = false;
        _diskProblem = null;
        Speed = 0;
        _lastError = null;
        Status = DownloadStatus.Probing;
        try
        {
            Phase = "Araçlar denetleniyor…";
            await _tools.EnsureAsync(needDeno: IsYouTube, p => Phase = p, ct);
            Directory.CreateDirectory(Folder);
            Directory.CreateDirectory(TempDir);
            OpenLog();

            // Siteler değişir: yt-dlp bir sayfayı çözemezse araçlar hemen güncellenir ve bir kez yeniden denenir.
            for (bool triedUpdate = false; ; )
            {
                try
                {
                    await ResolveAndDownloadAsync(fresh: triedUpdate, ct);
                    break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && !triedUpdate && LooksLikeOutdatedTools(ex))
                {
                    triedUpdate = true;
                    Log($"--- araçlar eski olabilir ({_lastError ?? ex.Message}); acil güncelleme");
                    Phase = "Site değişmiş olabilir, araçlar güncelleniyor…";
                    if (!await _tools.UpdateAfterFailureAsync(p => Phase = p, ct))
                    {
                        Log("--- güncellenecek yeni sürüm yok");
                        throw;
                    }
                    Log("--- araçlar güncellendi, yeniden deneniyor");
                    Phase = "Araçlar güncellendi, yeniden deneniyor…";
                }
            }

            Speed = 0;
            Phase = null;
            Interlocked.Exchange(ref _activeConnections, 0);
            if (FilePath is { } path && File.Exists(path))
                TotalSize = new FileInfo(path).Length;
            Interlocked.Exchange(ref _downloaded, Math.Max(TotalSize, 0));
            Status = DownloadStatus.Completed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Speed = 0;
            Phase = null;
            Interlocked.Exchange(ref _activeConnections, 0);
            Status = DownloadStatus.Paused;
        }
        catch (Exception ex)
        {
            Log("HATA: " + ex.Message);
            Speed = 0;
            Phase = null;
            Interlocked.Exchange(ref _activeConnections, 0);
            Error = ex is HttpRequestException h ? DescribeHttp(h) : ex.Message;
            LastException = ex;
            LostConnection = Connection.IsLost(ex) || ex is IOException && (_stalled || Connection.IsLost(_lastError));
            Status = DownloadStatus.Failed;
        }
        finally
        {
            // Oturum çerezleri diskte düz metin olarak kalmasın.
            try { File.Delete(CookiePath); } catch { }
            if (Status == DownloadStatus.Completed) TryDeleteTemp();
            lock (this)
            {
                _log?.Dispose();
                _log = null;
            }
        }
    }

    private async Task ResolveAndDownloadAsync(bool fresh, CancellationToken ct)
    {
        // Çözülen adresin süresi dolmuşsa (403) bir kez yeniden çözülür.
        for (int pass = 1; ; pass++)
        {
            Phase = "Video bilgisi alınıyor…";
            var info = await GetInfoAsync(fresh: fresh || pass > 1, ct);
            var parts = NativePart.From(info);
            if (parts is null)
            {
                Log("--- doğrudan adres yok, indirmeyi yt-dlp yapıyor");
                await RunYtDlpDownloadAsync(ct);
                return;
            }

            ChooseFileName(info, parts);
            try
            {
                await DownloadNativeAsync(parts, ct);
                return;
            }
            catch (HttpRequestException ex) when (pass == 1 && ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            {
                Log("--- adresin süresi dolmuş, yeniden çözülüyor");
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden && !IsYouTube)
            {
                // Taze adres de reddedildi: site (örn. TikTok) çok bağlantılı motorumuzu kabul etmiyor. yt-dlp tek bağlantıyla indirir.
                // YouTube hariç: orada 403, yt-dlp'nin eskidiğini gösterir (bkz. LooksLikeOutdatedTools).
                Log("--- site doğrudan indirmeyi reddetti, indirmeyi yt-dlp yapıyor");
                await RunYtDlpDownloadAsync(ct);
                return;
            }
        }
    }

    /// <summary>
    /// Hata, sitenin değişmesinden (araçların eskimesinden) kaynaklanıyor olabilir mi? Video gizli/silinmiş,
    /// DRM, oturum gerekiyor gibi güncellemeyle düzelmeyecek durumlar hariç; yt-dlp'nin verdiği hemen her
    /// hata ("Unable to extract", "nsig", "Requested format is not available", YouTube 403…) dahil.
    /// </summary>
    private bool LooksLikeOutdatedTools(Exception ex)
    {
        if (ex is ToolMissingException or UnauthorizedAccessException or DiskFullException) return false;
        if (Connection.IsLost(ex) || Connection.IsLost(_lastError)) return false; // internet yok, güncelleme işe yaramaz
        // YouTube'un verdiği adres 403 alıyorsa yt-dlp çoğunlukla YouTube'un yeni korumasını çözemiyordur.
        if (ex is HttpRequestException { StatusCode: HttpStatusCode.Forbidden } && IsYouTube) return true;
        var error = _lastError;
        if (string.IsNullOrEmpty(error))
            return ex is IOException && ex.Message.StartsWith("yt-dlp", StringComparison.Ordinal); // yt-dlp beklenmedik şekilde durdu
        string[] notFixable =
        [
            "DRM", "Private video", "Video unavailable", "HTTP Error 404", "HTTP Error 401", "Unauthorized",
            "login required", "This content isn't available", "is not a valid URL", "members-only",
            "age-restricted", "confirm your age", "No space left", "Permission denied",
            "Unsupported URL", "content is unreachable", "for the authentication", "logged-in",
            "No video could be found", "IP address is blocked",
        ];
        return !notFixable.Any(p => error.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    // ---- 1. Sayfayı çöz (yt-dlp -J) ----

    private async Task<JsonElement> GetInfoAsync(bool fresh, CancellationToken ct)
    {
        if (!fresh && File.Exists(InfoPath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(InfoPath) < InfoMaxAge)
        {
            try
            {
                using var cached = JsonDocument.Parse(await File.ReadAllBytesAsync(InfoPath, ct));
                return cached.RootElement.Clone();
            }
            catch (JsonException)
            {
            }
        }

        _withYouTubeSession = false; // önce her zaman oturumsuz
        for (int attempt = 1; ; attempt++)
        {
            _lastError = null;
            _withoutSession = attempt == 2 && UrlHelper.IsFacebook(Url);
            var args = new List<string> { Url, "-J" };
            args.AddRange(CommonArguments());
            var (exit, json) = await RunYtDlpCaptureAsync(args, ct);
            if (exit == 0 && json.Length > 0)
            {
                using var doc = JsonDocument.Parse(json);
                // Fotoğraflı hikâye gibi videosuz sayfalarda yt-dlp hata vermeden "null" döndürür.
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    _lastError = "Unsupported URL";
                    throw new IOException("Burada video yok; fotoğraf olabilir.");
                }
                await File.WriteAllTextAsync(InfoPath, json, new UTF8Encoding(false), ct);
                return doc.RootElement.Clone();
            }
            if (IsYouTube && IsBlockedAsBot(_lastError))
            {
                bool allowed = YouTubeSessionAllowed?.Invoke() == true;
                bool hasSession = Headers.ContainsKey(CookieFile.HeaderKey);
                if (!allowed || !hasSession || _withYouTubeSession)
                    throw new IOException(DescribeBlock(allowed, _withYouTubeSession));
                _withYouTubeSession = true;
                Log("--- YouTube engelledi, tarayıcı oturumuyla bir kez daha deneniyor");
                Phase = "YouTube engelledi, oturumunla deneniyor…";
                continue;
            }
            if (attempt >= 3 || IsPermanent(_lastError))
                throw new IOException(DescribeError(_lastError));
            Phase = "Video bilgisi alınamadı, yeniden deneniyor…";
            await Task.Delay(TimeSpan.FromSeconds(3 * attempt), ct);
        }
    }

    /// <summary>İndirilecek bir görüntü/ses dosyası: doğrudan adresi ve istek başlıkları.</summary>
    private sealed record NativePart(string Url, Dictionary<string, string> Headers, string Ext, long Size, long ChunkSize, string FormatId)
    {
        /// <summary>Tüm parçaların doğrudan HTTP adresi varsa liste, yoksa null (yt-dlp indirsin).</summary>
        public static List<NativePart>? From(JsonElement info)
        {
            if (info.TryGetProperty("is_live", out var live) && live.ValueKind == JsonValueKind.True) return null;

            var formats = new List<JsonElement>();
            if (info.TryGetProperty("requested_formats", out var rf) && rf.ValueKind == JsonValueKind.Array)
                formats.AddRange(rf.EnumerateArray());
            else
                formats.Add(info);
            if (formats.Count is 0 or > 2) return null;

            var parts = new List<NativePart>();
            foreach (var f in formats)
            {
                var protocol = Str(f, "protocol");
                var url = Str(f, "url");
                if (protocol is not ("https" or "http") || url is null) return null;

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (f.TryGetProperty("http_headers", out var h) && h.ValueKind == JsonValueKind.Object)
                    foreach (var p in h.EnumerateObject())
                        if (p.Value.ValueKind == JsonValueKind.String) headers[p.Name] = p.Value.GetString()!;
                if (Str(f, "cookies") is { } cookies && CookieHeader(cookies) is { } cookieHeader)
                    headers["Cookie"] = cookieHeader;

                long size = Num(f, "filesize") ?? Num(f, "filesize_approx") ?? 0;
                long chunk = f.TryGetProperty("downloader_options", out var d) && d.ValueKind == JsonValueKind.Object
                    ? Num(d, "http_chunk_size") ?? 0
                    : 0;
                var formatId = new string((Str(f, "format_id") ?? "x").Where(char.IsAsciiLetterOrDigit).Take(20).ToArray());
                parts.Add(new NativePart(url, headers, Str(f, "ext") ?? "mp4", size, chunk, formatId));
            }
            return parts;
        }

        /// <summary>
        /// yt-dlp çerezleri "ad=değer; Domain=…; Path=/; Secure; ad2=değer2; …" biçiminde verir;
        /// öznitelikler atılıp yalnız ad=değer çiftleri bırakılır.
        /// </summary>
        private static string? CookieHeader(string text)
        {
            string[] attributes = ["domain", "path", "expires", "max-age", "secure", "httponly", "samesite", "version", "comment"];
            var pairs = text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t.Contains('=') && !attributes.Contains(t[..t.IndexOf('=')].Trim().ToLowerInvariant()))
                .ToList();
            return pairs.Count > 0 ? string.Join("; ", pairs) : null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble() : null;

    private void ChooseFileName(JsonElement info, List<NativePart> parts)
    {
        if (FileName is not null) return;
        var ext = parts.Count == 1 ? parts[0].Ext : "mp4";
        string name;
        if (SuggestedName is { } s)
        {
            name = s.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s;
        }
        else
        {
            var title = Str(info, "title") ?? "video";
            if (title.Length > 150) title = title[..150];
            name = Str(info, "id") is { } id ? $"{title} [{id}]" : title;
        }
        FileName = FileNameHelper.MakeUnique(Folder, FileNameHelper.Sanitize(name + "." + ext));
    }

    // ---- 2. Kendi motorumuzla indir, ffmpeg ile birleştir ----

    private async Task DownloadNativeAsync(List<NativePart> parts, CancellationToken ct)
    {
        long known = parts.Sum(p => p.Size);
        TotalSize = known > 0 ? known : -1;
        long done = 0;
        var files = new List<string>();
        EnsureSpace(parts, known);

        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var path = PartFile(i, part);
            var name = Path.GetFileName(path);
            files.Add(path);

            // Önceki çalıştırmada bitmiş parça.
            if (File.Exists(path) && !File.Exists(path + HttpDownloadTask.PartExtension))
            {
                done += new FileInfo(path).Length;
                continue;
            }

            Phase = i > 0 ? "Ses indiriliyor" : null;
            var child = new HttpDownloadTask(_http, part.Url, TempDir, MaxSegments, part.Headers, fileName: name)
            {
                MaxRequestSize = part.ChunkSize,
            };
            Log($"--- parça {i}: {part.Ext}, {part.Size} bayt, istek sınırı {part.ChunkSize}");
            child.Start();
            while (child.IsRunning)
            {
                try
                {
                    await Task.Delay(500, ct);
                }
                catch (OperationCanceledException)
                {
                    await child.PauseAsync();
                    throw;
                }
                if (child.Status == DownloadStatus.Downloading) Status = DownloadStatus.Downloading;
                Interlocked.Exchange(ref _downloaded, done + child.Downloaded);
                Speed = child.Speed;
                Interlocked.Exchange(ref _activeConnections, child.ActiveConnections);
                if (known <= 0 && child.TotalSize > 0) TotalSize = done + child.TotalSize;
            }
            if (child.Status != DownloadStatus.Completed)
                throw child.LastException ?? new IOException(child.Error ?? "İndirme tamamlanamadı.");
            done += child.TotalSize;
            Interlocked.Exchange(ref _downloaded, done);
        }

        Speed = 0;
        Interlocked.Exchange(ref _activeConnections, 0);
        Phase = parts.Count > 1 ? "Görüntü ve ses birleştiriliyor…" : "Son düzenlemeler yapılıyor…";

        string output;
        if (parts.Count == 1)
        {
            output = files[0]; // tek dosya zaten oynatılabilir
        }
        else
        {
            output = Path.Combine(TempDir, "cikti" + Path.GetExtension(FileName));
            try
            {
                await FfmpegRunner.RemuxAsync(_tools, files, output, genPts: false, ct);
            }
            catch (IOException ex) when (!ct.IsCancellationRequested)
            {
                // Kodekler MP4'e sığmıyorsa (nadiren) MKV: her kodeği kabul eder.
                Log("--- MP4 olmadı, MKV deneniyor: " + ex.Message);
                output = Path.Combine(TempDir, "cikti.mkv");
                await FfmpegRunner.RemuxAsync(_tools, files, output, genPts: false, ct);
                FileName = FileNameHelper.MakeUnique(Folder, Path.ChangeExtension(FileName!, ".mkv"));
            }
        }

        if (File.Exists(FilePath))
            FileName = FileNameHelper.MakeUnique(Folder, FileName!, considerPartFiles: false);
        File.Move(output, FilePath!);
    }

    /// <summary>Kalan parçalar ve (görüntü ile ses ayrıysa) birleştirilmiş ikinci kopya diske sığacak mı?</summary>
    private void EnsureSpace(List<NativePart> parts, long known)
    {
        if (known <= 0) return; // boyut bilinmiyor; HttpDownloadTask sunucudan öğrenince denetler
        long present = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            var path = PartFile(i, parts[i]);
            // Yarım dosyanın yeri baştan ayrılmıştır: uzunluğu, diskte zaten tuttuğu yerdir.
            foreach (var file in new[] { path, path + HttpDownloadTask.PartExtension })
                if (File.Exists(file)) present += new FileInfo(file).Length;
        }
        DiskSpace.Ensure(TempDir, Math.Max(0, known - present) + (parts.Count > 1 ? known : 0));
        if (!DiskSpace.SameDrive(TempDir, Folder)) DiskSpace.Ensure(Folder, known);
    }

    /// <summary>Biçim kimliği adda: adres yeniden çözülüp başka bir kalite seçilirse eski parça karışmaz.</summary>
    private string PartFile(int index, NativePart part) => Path.Combine(TempDir, $"parca{index}-{part.FormatId}.{part.Ext}");

    // ---- 3. Yedek yol: indirmeyi yt-dlp yapar ----

    private async Task RunYtDlpDownloadAsync(CancellationToken ct)
    {
        if (FileName is null && SuggestedName is not null)
        {
            // Sayfa başlığından ad: çakışırsa "(1)" eklenir, hiçbir dosyanın üzerine yazılmaz.
            var name = SuggestedName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? SuggestedName : SuggestedName + ".mp4";
            FileName = FileNameHelper.MakeUnique(Folder, FileNameHelper.Sanitize(name));
        }

        // Akış sunucuları uzun indirmelerde bağlantıyı ara sıra keser ya da 403/429 verir. yt-dlp yarım
        // parçalardan devam ettiği için kendiliğinden yeniden başlatılır; her denemede paralel bağlantı
        // sayısı yarıya iner (sunucu yoğunsa daha az yüklenmek için).
        _fragments = MaxSegments;
        for (int attempt = 1; ; attempt++)
        {
            _lastError = null;
            _stalled = false;
            int exitCode = await RunYtDlpAsync(BuildDownloadArguments(), ct);
            ct.ThrowIfCancellationRequested();
            if (exitCode == 0) return;
            if (_diskProblem is { } problem) throw new DiskFullException(problem);
            if (_lastError?.Contains("No space left", StringComparison.OrdinalIgnoreCase) == true)
                throw new DiskFullException(DiskSpace.FullMessage);

            var error = _stalled ? "Sunucu bir süredir veri göndermiyor." : _lastError;
            if (attempt >= MaxAttempts || IsPermanent(error))
                throw new IOException(DescribeError(error));

            _fragments = Math.Max(2, _fragments / 2);
            Speed = 0;
            Interlocked.Exchange(ref _activeConnections, 0);
            for (int s = Math.Min(30, 3 * attempt); s > 0; s--)
            {
                Phase = $"Bağlantı kesildi, {s} sn sonra devam edilecek ({attempt}/{MaxAttempts - 1})";
                await Task.Delay(1000, ct);
            }
            Phase = "Kaldığı yerden devam ediliyor…";
        }
    }

    private ProcessStartInfo YtDlpStartInfo(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(_tools.YtDlpPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = TempDir,
        };
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUTF8"] = "1";
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        return psi;
    }

    /// <summary>yt-dlp'yi çalıştırır, standart çıktıyı (JSON) bütün olarak döndürür.</summary>
    private async Task<(int Exit, string Output)> RunYtDlpCaptureAsync(List<string> args, CancellationToken ct)
    {
        Log($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} yt-dlp: video bilgisi");
        using var process = new Process { StartInfo = YtDlpStartInfo(args) };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { Log(e.Data); OnError(e.Data); } };
        process.Start();
        CpuLimiter.Throttle(process);
        process.BeginErrorReadLine();
        await using var registration = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });
        var output = await process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        await process.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        Log($"=== çıkış kodu {process.ExitCode}");
        return (process.ExitCode, output.Trim());
    }

    private async Task<int> RunYtDlpAsync(List<string> args, CancellationToken ct)
    {
        Log($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} yt-dlp indiriyor (-N {_fragments})");
        using var process = new Process { StartInfo = YtDlpStartInfo(args), EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) { Touch(); OnOutput(e.Data); } };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { Touch(); Log(e.Data); OnError(e.Data); } };
        Touch();
        process.Start();
        CpuLimiter.Throttle(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // Duraklat: yt-dlp ve başlattığı ffmpeg birlikte kapatılır.
        await using var registration = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); } catch { }
        });

        // Bekçi: indirme sürerken uzun süre hiç çıktı yoksa yt-dlp takılmıştır; kapatılıp yeniden denenir.
        // Birleştirme/dönüştürme sırasında (Phase dolu) uzun sessizlik normaldir.
        var exited = process.WaitForExitAsync(CancellationToken.None);
        while (await Task.WhenAny(exited, Task.Delay(5000, CancellationToken.None)) != exited)
        {
            var idle = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastActivity));
            if (Status == DownloadStatus.Downloading && Phase is null && idle > StallTimeout)
            {
                _stalled = true;
                Log($"--- {StallTimeout.TotalSeconds:0} sn veri gelmedi, yeniden başlatılıyor");
                try { process.Kill(entireProcessTree: true); } catch { }
            }
            else if (_diskProblem is null && Status == DownloadStatus.Downloading && Phase is null && TotalSize > 0
                     && DiskSpace.Check(TempDir, TotalSize - Downloaded) is { } problem)
            {
                _diskProblem = problem;
                Log("--- " + problem);
                try { process.Kill(entireProcessTree: true); } catch { }
            }
        }
        process.WaitForExit(); // çıktı olaylarının bitmesini bekle
        Log($"=== çıkış kodu {process.ExitCode}");
        _log?.Flush();
        return process.ExitCode;
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivity, DateTime.UtcNow.Ticks);

    /// <summary>Hem bilgi çözmede hem indirmede kullanılan ayarlar: kalite, çerezler, başlıklar.</summary>
    private List<string> CommonArguments()
    {
        var args = new List<string>
        {
            "--no-playlist", "--no-colors", "--encoding", "utf-8", "--socket-timeout", "30",
            // Seçilen sınırı aşmayan en yüksek çözünürlük; eşitse her yerde açılan ve oynatması
            // işlemciyi en az yoran H.264/AAC tercih edilir.
            "-f", "bv*+ba/b",
            "-S", (MaxHeight > 0 ? $"res:{MaxHeight}" : "res") + ",fps,vcodec:h264,acodec:aac",
        };

        if (_tools.HasDeno)
        {
            args.Add("--js-runtimes");
            args.Add("deno:" + _tools.DenoPath);
        }

        // Akış sunucuları genelde Referer/Origin/çerez ister. YouTube'a yalnız kullanıcı izin verdiyse
        // ve oturumsuz istek engellendiyse çerez dosyası gönderilir (bkz. GetInfoAsync); başka başlık gönderilmez.
        if (!IsYouTube || _withYouTubeSession)
        {
            // Alan adı bilgili çerez dosyası varsa düz Cookie başlığı yerine o kullanılır: yt-dlp her isteğe
            // (başka alt alan adları dahil) doğru çerezleri kendisi ekler.
            bool hasCookieFile = false;
            if (!_withoutSession && Headers.TryGetValue(CookieFile.HeaderKey, out var cookieText))
            {
                try
                {
                    File.WriteAllText(CookiePath, cookieText, new UTF8Encoding(false));
                    args.Add("--cookies");
                    args.Add(CookiePath);
                    hasCookieFile = true;
                }
                catch
                {
                }
            }
            foreach (var (name, value) in Headers)
            {
                if (IsYouTube) break;
                if (name.StartsWith("x-indirici-", StringComparison.OrdinalIgnoreCase)) continue;
                if (_withoutSession && name.Equals("cookie", StringComparison.OrdinalIgnoreCase)) continue;
                if (hasCookieFile && name.Equals("cookie", StringComparison.OrdinalIgnoreCase)) continue;
                args.Add("--add-header");
                args.Add($"{name}:{value}");
            }
        }
        return args;
    }

    private List<string> BuildDownloadArguments()
    {
        string output = BaseName is { } b
            ? b.Replace("%", "%%") + ".%(ext)s"
            : "%(title).150B [%(id)s].%(ext)s";

        // Bilgi zaten çözüldüyse yeniden çözülmez (YouTube'da ~5 sn işlemci tasarrufu).
        var args = File.Exists(InfoPath)
            ? new List<string> { "--load-info-json", InfoPath }
            : new List<string> { Url };
        args.AddRange(
        [
            "-P", "home:" + Folder,
            "-P", "temp:" + TempDir,
            "-o", output,
            "--newline", "--progress", "--progress-delta", "0.5",
            "--progress-template",
            $"download:{ProgressTag} %(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress.fragment_count)s",
            "--print", $"after_move:{FileTag} %(filepath)s",
            "--no-mtime", "--windows-filenames",
            "-N", Math.Max(1, _fragments).ToString(CultureInfo.InvariantCulture),
            "--retries", "10", "--fragment-retries", "10",
            // Varsayılanda yt-dlp inemeyen parçayı atlar ve videoda boşluk kalır. Bunun yerine dursun:
            // bizim yeniden deneme döngümüz kaldığı yerden devam eder, dosya eksiksiz olur.
            "--abort-on-unavailable-fragments",
            "--ffmpeg-location", _tools.FfmpegDir,
            "--merge-output-format", "mp4",
        ]);
        args.AddRange(CommonArguments());
        return args;
    }

    /// <summary>
    /// Sorun bildirimi için yt-dlp'nin hata ve durum satırları: %LocalAppData%\Indirici\logs\{Id}.log
    /// (ilerleme satırları yazılmaz).
    /// </summary>
    private void OpenLog()
    {
        if (_log is not null) return;
        try
        {
            var dir = Path.Combine(Path.GetDirectoryName(_tools.ToolsDir)!, "logs");
            Directory.CreateDirectory(dir);
            _log = new StreamWriter(Path.Combine(dir, $"{Id}.log"), append: true, Encoding.UTF8) { AutoFlush = false };
        }
        catch
        {
        }
    }

    private void Log(string line)
    {
        try
        {
            lock (this) _log?.WriteLine(line);
        }
        catch
        {
        }
    }

    private static bool IsPermanent(string? error)
    {
        if (string.IsNullOrEmpty(error)) return false;
        string[] permanent =
        [
            "DRM", "Unsupported URL", "Private video", "Video unavailable", "HTTP Error 404", "Sign in to confirm",
            "Requested format is not available", "login required", "This content isn't available",
            "is not a valid URL", "No video formats found", "HTTP Error 401", "Unauthorized", "content is unreachable",
            "Account authentication is required", "only works when logged-in", "No video could be found", "IP address is blocked",
        ];
        return permanent.Any(p => error.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    private void OnOutput(string line)
    {
        if (line.StartsWith(ProgressTag, StringComparison.Ordinal))
        {
            ParseProgress(line[ProgressTag.Length..].Trim());
            return;
        }
        Log(line);
        if (line.StartsWith(FileTag, StringComparison.Ordinal))
        {
            var path = line[FileTag.Length..].Trim();
            FileName = Path.GetFileName(path);
            return;
        }
        if (line.StartsWith("[download] Destination:", StringComparison.Ordinal))
        {
            Status = DownloadStatus.Downloading;
            Phase = null;
        }
        else if (line.StartsWith("[Merger]", StringComparison.Ordinal))
        {
            Phase = "Görüntü ve ses birleştiriliyor…";
            Speed = 0;
        }
        else if (line.StartsWith("[FixupM3u8]", StringComparison.Ordinal) || line.StartsWith("[VideoRemuxer]", StringComparison.Ordinal)
                 || line.StartsWith("[VideoConvertor]", StringComparison.Ordinal) || line.StartsWith("[Fixup", StringComparison.Ordinal))
        {
            Phase = "MP4'e dönüştürülüyor…";
            Speed = 0;
        }
        else if (line.Contains("has already been downloaded", StringComparison.Ordinal))
        {
            Phase = "Bu dosya zaten indirilmiş";
        }
    }

    private void OnError(string line)
    {
        if (line.StartsWith("ERROR:", StringComparison.Ordinal))
            _lastError = line[6..].Trim();
    }

    private void ParseProgress(string data)
    {
        var parts = data.Split('|');
        if (parts.Length < 5) return;
        long downloaded = ParseLong(parts[0]);
        long total = ParseLong(parts[1]);
        long estimate = ParseLong(parts[2]);
        double speed = ParseDouble(parts[3]);
        long fragments = ParseLong(parts[4]);

        if (Status != DownloadStatus.Downloading || Phase is not null && !Phase.StartsWith("Görüntü", StringComparison.Ordinal))
        {
            Status = DownloadStatus.Downloading;
            Phase = null;
        }
        if (downloaded >= 0) Interlocked.Exchange(ref _downloaded, downloaded);
        TotalSize = total > 0 ? total : estimate > 0 ? estimate : -1;
        Speed = speed > 0 ? speed : 0;
        Interlocked.Exchange(ref _activeConnections, fragments > 0 ? _fragments : 1);
    }

    private static long ParseLong(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (long)v : -1;

    private static double ParseDouble(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static string DescribeHttp(HttpRequestException ex) => ex.StatusCode switch
    {
        HttpStatusCode.Forbidden => "Erişim reddedildi (403). Sayfayı yenileyip yeniden deneyin.",
        HttpStatusCode.NotFound => "Video bulunamadı (404).",
        { } code => $"Sunucu hatası ({(int)code}).",
        _ => "Bağlantı hatası: " + ex.Message,
    };

    /// <summary>YouTube çok istek gelen bağlantıyı bir süre engeller (429 + "Sign in to confirm you're not a bot").</summary>
    private static bool IsBlockedAsBot(string? error) => error?.Contains("not a bot", StringComparison.OrdinalIgnoreCase) == true;

    private static string DescribeBlock(bool allowed, bool triedSession) =>
        triedSession
            ? "YouTube oturumunuzla da izin vermedi. Tarayıcıda YouTube'a giriş yaptığınızdan emin olun ve birkaç saat bekleyin; sık denemek engeli uzatabilir."
        : allowed
            ? "YouTube geçici olarak engelledi ve bu indirmede oturum bilgisi yok. Videoyu tarayıcıda açıp üzerindeki \"İndir\" düğmesiyle yeniden başlatın."
            : "YouTube, internet bağlantınızdan çok fazla istek geldiği için indirmeyi geçici olarak engelledi. Birkaç saat bekleyip \"Devam Et\"e basın. Beklemeden denemek için: Seçenekler › YouTube oturumu.";

    private static string DescribeError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return "yt-dlp beklenmedik şekilde durdu.";
        if (Connection.IsLost(error))
            return "Bağlantı kurulamadı. İnterneti denetleyip yeniden deneyin.";
        if (error.Contains("DRM", StringComparison.OrdinalIgnoreCase))
            return "Bu video DRM ile korunuyor; indirilemez.";
        if (error.Contains("Unsupported URL", StringComparison.OrdinalIgnoreCase))
            return "Bu sayfada indirilebilecek bir video bulunamadı.";
        if (error.Contains("for the authentication", StringComparison.OrdinalIgnoreCase) || error.Contains("registered users", StringComparison.OrdinalIgnoreCase)
            || error.Contains("logged-in", StringComparison.OrdinalIgnoreCase))
            return "Site oturum istiyor ya da video kaldırılmış. Tarayıcıda siteye giriş yapın, videoyu açıp üzerindeki \"İndir\" düğmesini kullanın.";
        if (error.Contains("No video could be found", StringComparison.OrdinalIgnoreCase))
            return "Bu gönderide video yok.";
        if (error.Contains("IP address is blocked", StringComparison.OrdinalIgnoreCase))
            return "Site bu videoya bulunduğunuz yerden izin vermiyor ya da video kaldırılmış.";
        if (error.Contains("HTTP Error 403", StringComparison.OrdinalIgnoreCase))
            return "Erişim reddedildi (403). Sayfayı yenileyip videoyu tekrar oynatın, sonra yeniden deneyin.";
        if (error.Contains("HTTP Error 404", StringComparison.OrdinalIgnoreCase))
            return "Akış bulunamadı (404). Bağlantının süresi dolmuş olabilir.";
        if (error.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase))
            return "YouTube bu video için oturum istiyor (örneğin yaş sınırı); indirilemez.";
        if (error.Contains("HTTP Error 401", StringComparison.OrdinalIgnoreCase) || error.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase)
            || error.Contains("login required", StringComparison.OrdinalIgnoreCase))
            return "Site oturum istiyor. Tarayıcıda siteye giriş yapıp sayfayı yenileyin, sonra yeniden deneyin.";
        if (error.Contains("Private video", StringComparison.OrdinalIgnoreCase))
            return "Bu video gizli.";
        return error;
    }

    private void TryDeleteTemp()
    {
        try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, recursive: true); } catch { }
    }

    public override void DeleteTemporaryFiles()
    {
        TryDeleteTemp();
        // Eski sürümler parçaları indirme klasörüne yazıyordu.
        if (BaseName is not { } baseName || !Directory.Exists(Folder)) return;
        foreach (var file in Directory.EnumerateFiles(Folder, baseName + ".*"))
        {
            var name = Path.GetFileName(file);
            if (name.Contains(".part", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase)
                || name.Contains(".temp.", StringComparison.OrdinalIgnoreCase)
                || name.Contains("-Frag", StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(file); } catch { }
            }
        }
    }
}

public static class UrlHelper
{
    public static bool IsFacebook(string url) => IsOn(url, "facebook.com", "fb.watch");

    /// <summary>Elle eklenen bağlantı bir dosya değil, videosunu yt-dlp'nin çözeceği bir sayfa mı?</summary>
    public static bool IsVideoPage(string url) => !HasFileExtension(url) && (IsYouTube(url) || IsOn(url, VideoSites));

    // Eklentideki sites.js ile aynı siteler. Listede olmayan sayfalar için bkz. MainWindow.AddUrlAsync.
    private static readonly string[] VideoSites =
    [
        "instagram.com", "facebook.com", "fb.watch", "x.com", "twitter.com", "tiktok.com", "reddit.com", "v.redd.it",
        "pinterest.com", "pin.it", "linkedin.com", "twitch.tv", "tumblr.com", "dailymotion.com", "dai.ly", "vk.com",
        "vkvideo.ru", "streamable.com", "rumble.com", "9gag.com", "ted.com", "bilibili.com", "vimeo.com", "imgur.com",
    ];

    /// <summary>Adres doğrudan bir dosyayı mı gösteriyor (i.imgur.com/x.mp4 gibi)? .html sayfadır, dosya sayılmaz.</summary>
    private static bool HasFileExtension(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && System.Text.RegularExpressions.Regex.IsMatch(uri.AbsolutePath,
            @"\.(mp4|webm|mkv|mov|m4v|mp3|m4a|wav|jpe?g|png|gif|webp|pdf|zip|rar|7z|exe|msi)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static bool IsOn(string url, params string[] domains)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        return domains.Any(d => host == d || host.EndsWith("." + d, StringComparison.Ordinal));
    }

    public static bool IsYouTube(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        return host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com" or "youtu.be"
               || host.EndsWith(".youtube.com");
    }
}
