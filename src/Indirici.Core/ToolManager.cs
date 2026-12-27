using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Indirici.Core;

public sealed class ToolMissingException(string message) : Exception(message);

/// <summary>
/// Akış ve YouTube indirmeleri için dış araçlar:
///  • yt-dlp  — sayfayı/akışı çözer, parçaları indirir (YouTube dahil binlerce site)
///  • ffmpeg  — görüntü ile sesi birleştirir, kapsayıcıyı MP4'e çevirir
///  • Deno    — YouTube'un JavaScript sınamalarını çözmek için yt-dlp'nin istediği çalışma ortamı
/// Yalnız resmî GitHub sürümlerinden indirilir ve yayımlanan SHA-256 özetiyle doğrulanır.
///
/// KENDİNİ GÜNCEL TUTMA (sitelerin değişmesine karşı):
///  • Düzenli bakım (UpdateIfDueAsync): yt-dlp günde bir, Deno haftada bir, ffmpeg ayda bir denetlenir.
///  • Acil güncelleme (UpdateAfterFailureAsync): bir site çözülemezse yt-dlp'nin kararlı VE gece (nightly)
///    sürümüne bakılır; hangisi daha yeniyse kurulur. YouTube düzeltmeleri çoğu zaman önce nightly'de çıkar.
///  • Her araç önce yan klasöre açılır, sonra yer değiştirilir: güncelleme yarıda kalsa da eski sürüm çalışır.
///  • Durum: %LocalAppData%\Indirici\tools\guncelleme.json
/// </summary>
public sealed class ToolManager(string toolsDir, HttpClient http)
{
    private enum ToolKind { YtDlp, Ffmpeg, Deno }

    /// <param name="Repo">Sürüm denetimi için GitHub deposu (…/releases/latest buradan sorulur).</param>
    private sealed record Tool(string Name, ToolKind Kind, string Url, string SumsUrl, string AssetName, int SizeMb, string Repo);

    // Klasör sürümü: tek dosyalık yt-dlp.exe her açılışta kendini geçici klasöre açar
    // (~3 sn, ~1 sn işlemci). Bu sürüm açılmış hâlde durur, ~0,8 sn'de başlar.
    private static readonly Tool YtDlp = new("yt-dlp", ToolKind.YtDlp,
        "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_win.zip",
        "https://github.com/yt-dlp/yt-dlp/releases/latest/download/SHA2-256SUMS",
        "yt-dlp_win.zip", 24, "https://github.com/yt-dlp/yt-dlp");

    /// <summary>yt-dlp'nin her gece derlenen sürümü: site düzeltmeleri kararlı sürümden günler önce burada olur.</summary>
    private static readonly Tool YtDlpNightly = new("yt-dlp (gece sürümü)", ToolKind.YtDlp,
        "https://github.com/yt-dlp/yt-dlp-nightly-builds/releases/latest/download/yt-dlp_win.zip",
        "https://github.com/yt-dlp/yt-dlp-nightly-builds/releases/latest/download/SHA2-256SUMS",
        "yt-dlp_win.zip", 24, "https://github.com/yt-dlp/yt-dlp-nightly-builds");

    private static readonly Tool Ffmpeg = new("ffmpeg", ToolKind.Ffmpeg,
        "https://github.com/yt-dlp/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl-shared.zip",
        "https://github.com/yt-dlp/FFmpeg-Builds/releases/download/latest/checksums.sha256",
        "ffmpeg-master-latest-win64-gpl-shared.zip", 88, "https://github.com/yt-dlp/FFmpeg-Builds");

    private static readonly Tool Deno = new("Deno", ToolKind.Deno,
        "https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip",
        "https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip.sha256sum",
        "deno-x86_64-pc-windows-msvc.zip", 44, "https://github.com/denoland/deno");

    /// <summary>Düzenli bakım aralıkları.</summary>
    private static readonly Dictionary<string, TimeSpan> CheckEvery = new()
    {
        ["yt-dlp"] = TimeSpan.FromDays(1),
        ["Deno"] = TimeSpan.FromDays(7),
        ["ffmpeg"] = TimeSpan.FromDays(30),
    };

    /// <summary>Acil güncelleme en fazla bu sıklıkta yapılır (birçok indirme aynı anda bozulursa GitHub'a yüklenilmesin).</summary>
    private static readonly TimeSpan RescueInterval = TimeSpan.FromMinutes(15);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly SemaphoreSlim _rescueLock = new(1, 1);
    private DateTime _lastRescue = DateTime.MinValue;
    private bool _lastRescueChanged;

    public string ToolsDir { get; } = toolsDir;
    private string YtDlpDir => Path.Combine(ToolsDir, "yt-dlp");
    /// <summary>Eski sürümlerin kurduğu tek dosyalık yt-dlp.</summary>
    private string OldYtDlpPath => Path.Combine(ToolsDir, "yt-dlp.exe");
    public string YtDlpPath => File.Exists(Path.Combine(YtDlpDir, "yt-dlp.exe")) || !File.Exists(OldYtDlpPath)
        ? Path.Combine(YtDlpDir, "yt-dlp.exe")
        : OldYtDlpPath;
    public string FfmpegDir => Path.Combine(ToolsDir, "ffmpeg");
    public string DenoPath => Path.Combine(ToolsDir, "deno.exe");
    private string StatePath => Path.Combine(ToolsDir, "guncelleme.json");

    public bool HasYtDlp => File.Exists(YtDlpPath);
    public bool HasFfmpeg => File.Exists(Path.Combine(FfmpegDir, "ffmpeg.exe"));
    public bool HasDeno => File.Exists(DenoPath);

    /// <summary>Eksik araçları indirmeden önce kullanıcıya sorulur. Atanmazsa indirilmez.</summary>
    public Func<string, Task<bool>>? ConfirmDownload { get; set; }

    /// <summary>Bakım ve acil güncellemelerin kısa kaydı (tanı raporunda gösterilir).</summary>
    public event Action<string>? Logged;

    /// <summary>Gereken araçlar yoksa (kullanıcı onaylarsa) indirir.</summary>
    public async Task EnsureAsync(bool needDeno, Action<string>? progress, CancellationToken ct, bool needYtDlp = true)
    {
        await _lock.WaitAsync(ct);
        try
        {
            // Eski tek dosyalık yt-dlp: kullanıcı zaten onay vermişti, sormadan klasör sürümüne geçilir.
            if (needYtDlp && YtDlpPath == OldYtDlpPath)
            {
                try
                {
                    await InstallAsync(YtDlp, progress, ct);
                    try { File.Delete(OldYtDlpPath); } catch { }
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // Yükseltme olmazsa eski sürümle devam.
                }
            }

            var missing = new List<Tool>();
            if (needYtDlp && !HasYtDlp) missing.Add(YtDlp);
            if (!HasFfmpeg) missing.Add(Ffmpeg);
            if (needDeno && !HasDeno) missing.Add(Deno);
            if (missing.Count == 0) return;

            var list = string.Join("\n", missing.Select(t => $"  • {t.Name} (~{t.SizeMb} MB)"));
            var message =
                "Akış ve YouTube videolarını indirmek için şu ücretsiz, açık kaynak araçlar gerekiyor:\n\n" +
                list + "\n\nResmî GitHub sürümlerinden indirilip doğrulanacak. Bu bir kerelik bir işlem. İndirilsin mi?";
            if (ConfirmDownload is null || !await ConfirmDownload(message))
                throw new ToolMissingException("Gerekli araçlar (yt-dlp, ffmpeg) indirilmedi.");

            Directory.CreateDirectory(ToolsDir);
            var state = LoadState();
            foreach (var tool in missing)
            {
                var sum = await InstallAsync(tool, progress, ct);
                if (tool.Kind == ToolKind.Ffmpeg) state.FfmpegSum = sum;
                state.LastCheck[tool.Kind == ToolKind.YtDlp ? "yt-dlp" : tool.Name] = DateTime.Now;
            }
            SaveState(state);
        }
        finally
        {
            _lock.Release();
        }
    }

    // ---- Kurulum ----

    /// <summary>İndirir, SHA-256 ile doğrular, yan klasöre açıp yerine koyar. Doğrulanan özeti döndürür.</summary>
    private async Task<string> InstallAsync(Tool tool, Action<string>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(ToolsDir);
        var tmp = Path.Combine(ToolsDir, "_indiriliyor");
        Directory.CreateDirectory(tmp);
        try
        {
            // Kendi çok bağlantılı motorumuzla indir.
            var task = new HttpDownloadTask(http, tool.Url, tmp, 8, fileName: tool.AssetName);
            task.Start();
            while (task.IsRunning)
            {
                await Task.Delay(300, CancellationToken.None);
                if (ct.IsCancellationRequested)
                {
                    await task.PauseAsync();
                    ct.ThrowIfCancellationRequested();
                }
                var pct = task.TotalSize > 0 ? task.Downloaded * 100 / task.TotalSize : 0;
                progress?.Invoke($"{tool.Name} indiriliyor… %{pct}");
            }
            if (task.Status != DownloadStatus.Completed)
                throw new IOException($"{tool.Name} indirilemedi: {task.Error}");

            progress?.Invoke($"{tool.Name} doğrulanıyor…");
            var file = task.FilePath!;
            var expected = await ExpectedHashAsync(tool, ct);
            string actual;
            await using (var fs = File.OpenRead(file))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"{tool.Name} doğrulanamadı (özet eşleşmiyor). Güvenlik için kurulmadı.");

            progress?.Invoke($"{tool.Name} kuruluyor…");
            switch (tool.Kind)
            {
                case ToolKind.YtDlp:
                    ReplaceDirectory(YtDlpDir, fresh => ZipFile.ExtractToDirectory(file, fresh), "yt-dlp.exe");
                    break;
                case ToolKind.Ffmpeg:
                    // Arşivdeki bin/ klasörü: ffmpeg.exe, ffprobe.exe ve DLL'ler.
                    ReplaceDirectory(FfmpegDir, fresh =>
                    {
                        using var zip = ZipFile.OpenRead(file);
                        foreach (var entry in zip.Entries)
                        {
                            var parts = entry.FullName.Split('/');
                            if (parts.Length == 3 && parts[1] == "bin" && parts[2].Length > 0)
                                entry.ExtractToFile(Path.Combine(fresh, parts[2]), overwrite: true);
                        }
                    }, "ffmpeg.exe");
                    break;
                default:
                {
                    using var zip = ZipFile.OpenRead(file);
                    var exe = zip.Entries.First(e => e.Name.Equals("deno.exe", StringComparison.OrdinalIgnoreCase));
                    var fresh = DenoPath + ".yeni";
                    exe.ExtractToFile(fresh, overwrite: true);
                    File.Move(fresh, DenoPath, overwrite: true); // kullanımdaysa hata verir: sonra denenir
                    break;
                }
            }
            Log($"{tool.Name} kuruldu ({tool.Url.Split('/')[4]})");
            return actual;
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Önce "&lt;klasör&gt;.yeni" içine açar, sonra eskisiyle yer değiştirir: yarım kurulum kalmaz.
    /// Eski klasör kullanımdaysa (araç çalışıyorsa) taşınamaz ve IOException fırlar; eski sürüm yerinde kalır.
    /// </summary>
    private static void ReplaceDirectory(string target, Action<string> fill, string mustContain)
    {
        var fresh = target + ".yeni";
        if (Directory.Exists(fresh)) Directory.Delete(fresh, recursive: true);
        Directory.CreateDirectory(fresh);
        fill(fresh);
        if (!File.Exists(Path.Combine(fresh, mustContain)))
            throw new IOException($"Arşiv beklenen dosyayı içermiyor: {mustContain}");
        var old = target + ".eski";
        if (Directory.Exists(old)) Directory.Delete(old, recursive: true);
        if (Directory.Exists(target)) Directory.Move(target, old);
        Directory.Move(fresh, target);
        try { Directory.Delete(old, recursive: true); } catch { }
    }

    private async Task<string> ExpectedHashAsync(Tool tool, CancellationToken ct)
    {
        var text = await http.GetStringAsync(tool.SumsUrl, ct);
        foreach (var line in text.Split('\n'))
        {
            // Biçim: "<özet>  <dosya>" ya da (Deno) PowerShell çıktısı "Hash : <özet>"
            if (tool.Kind == ToolKind.Deno || IsLineFor(line, tool.AssetName))
            {
                var m = Regex.Match(line, "[A-Fa-f0-9]{64}");
                if (m.Success) return m.Value;
            }
        }
        throw new IOException($"{tool.Name} için doğrulama özeti bulunamadı.");
    }

    /// <summary>"özet  dosya" satırında dosya adı tam eşleşmeli (yt-dlp_win.zip ≠ yt-dlp_win_x86.zip).</summary>
    private static bool IsLineFor(string line, string asset)
    {
        var name = line.Trim().Split((char[])[' ', '\t', '*'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return string.Equals(name, asset, StringComparison.OrdinalIgnoreCase);
    }

    // ---- Güncelleme ----

    /// <summary>
    /// Düzenli bakım: zamanı gelen araçları günceller. Uygulama açılışında ve açık kaldığı sürece 6 saatte bir
    /// çağrılır. Hiçbir zaman istisna fırlatmaz; ağ yoksa bir sonraki sefere kalır.
    /// </summary>
    public async Task UpdateIfDueAsync(CancellationToken ct = default)
    {
        var state = LoadState();
        async Task Run(string key, bool installed, Func<Task<bool?>> update)
        {
            if (!installed || ct.IsCancellationRequested) return;
            if (state.LastCheck.TryGetValue(key, out var last) && DateTime.Now - last < CheckEvery[key]) return;
            if (await update() is not null)
            {
                state.LastCheck[key] = DateTime.Now; // denetim başarılıysa (güncel ya da güncellendi)
                SaveState(state);
            }
        }

        await Run("yt-dlp", HasYtDlp, () => TryUpdateYtDlpAsync(allowNightly: false, null, ct));
        await Run("Deno", HasDeno, () => TryUpdateDenoAsync(null, ct));
        await Run("ffmpeg", HasFfmpeg, () => TryUpdateFfmpegAsync(state, null, ct));
    }

    /// <summary>
    /// Acil güncelleme: bir site çözülemediğinde çağrılır. yt-dlp'nin kararlı ve gece sürümünden yenisini,
    /// Deno'nun da yenisini kurar. Yeni bir şey kurulduysa (ya da az önce başka bir indirme için kurulduysa)
    /// true: indirme bir kez yeniden denenmeye değer.
    /// </summary>
    public async Task<bool> UpdateAfterFailureAsync(Action<string>? progress, CancellationToken ct)
    {
        await _rescueLock.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow - _lastRescue < RescueInterval) return _lastRescueChanged;
            Log("Acil güncelleme: bir site çözülemedi, araçlar denetleniyor");
            bool changed = false;
            if (HasYtDlp) changed |= await TryUpdateYtDlpAsync(allowNightly: true, progress, ct) == true;
            if (HasDeno) changed |= await TryUpdateDenoAsync(progress, ct) == true;
            _lastRescue = DateTime.UtcNow;
            _lastRescueChanged = changed;
            if (!changed) Log("Acil güncelleme: araçlar zaten en yeni sürümde");
            return changed;
        }
        finally
        {
            _rescueLock.Release();
        }
    }

    /// <summary>Eski adıyla korunuyor: yalnız kararlı yt-dlp'yi denetler. Güncel ya da güncellendiyse true.</summary>
    public async Task<bool> UpdateYtDlpAsync(CancellationToken ct = default) =>
        await TryUpdateYtDlpAsync(allowNightly: false, null, ct) is not null;

    /// <summary>null: denetlenemedi (ağ yok vb.), false: zaten güncel, true: yeni sürüm kuruldu.</summary>
    private async Task<bool?> TryUpdateYtDlpAsync(bool allowNightly, Action<string>? progress, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var best = YtDlp;
            var bestTag = await LatestTagAsync(YtDlp.Repo, ct);
            if (allowNightly && await LatestTagAsync(YtDlpNightly.Repo, ct) is { } nightly
                && (bestTag is null || CompareVersions(nightly, bestTag) > 0))
            {
                best = YtDlpNightly;
                bestTag = nightly;
            }
            if (bestTag is null) return null;

            var installed = ExtractVersion(await RunAsync(YtDlpPath, "--version", ct));
            // Gece sürümü kuruluysa ve kararlı sürümden yeniyse geri dönülmez.
            if (YtDlpPath != OldYtDlpPath && installed is not null && CompareVersions(installed, bestTag) >= 0) return false;

            await InstallAsync(best, progress, ct);
            try { File.Delete(OldYtDlpPath); } catch { }
            Log($"yt-dlp {installed ?? "?"} → {bestTag}");
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log("yt-dlp güncellenemedi: " + ex.Message);
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<bool?> TryUpdateDenoAsync(Action<string>? progress, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var latest = await LatestTagAsync(Deno.Repo, ct);
            if (latest is null) return null;
            var installed = ExtractVersion((await RunAsync(DenoPath, "--version", ct)).Split('\n')[0]);
            if (installed is not null && CompareVersions(installed, latest) >= 0) return false;
            await InstallAsync(Deno, progress, ct);
            Log($"Deno {installed ?? "?"} → {latest}");
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log("Deno güncellenemedi: " + ex.Message);
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// ffmpeg'in "latest" sürümünün etiketi hiç değişmez; yayımlanan özet değiştiyse yeni sürüm vardır.
    /// İlk denetimde (özet bilinmiyorsa) mevcut kurulum güncel kabul edilir.
    /// </summary>
    private async Task<bool?> TryUpdateFfmpegAsync(ToolState state, Action<string>? progress, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var remote = await ExpectedHashAsync(Ffmpeg, ct);
            if (state.FfmpegSum is null)
            {
                state.FfmpegSum = remote;
                return false;
            }
            if (remote.Equals(state.FfmpegSum, StringComparison.OrdinalIgnoreCase)) return false;
            state.FfmpegSum = await InstallAsync(Ffmpeg, progress, ct);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log("ffmpeg güncellenemedi: " + ex.Message);
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>".../releases/latest" son sürümün sayfasına yönlenir: ".../releases/tag/2026.12.12" → "2026.12.12".</summary>
    private async Task<string?> LatestTagAsync(string repo, CancellationToken ct)
    {
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, repo + "/releases/latest");
            using var response = await http.SendAsync(head, ct);
            var tag = response.RequestMessage?.RequestUri?.Segments.LastOrDefault()?.Trim('/');
            return string.IsNullOrEmpty(tag) || tag == "latest" ? null : tag;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Metindeki ilk "1.2.3" biçimli sürüm ("deno 2.5.6 (stable…)" → "2.5.6").</summary>
    internal static string? ExtractVersion(string text)
    {
        var m = Regex.Match(text ?? "", @"\d+(?:\.\d+)+");
        return m.Success ? m.Value : null;
    }

    /// <summary>Sürümleri sayı sayı karşılaştırır: "2026.12.15.232913" &gt; "2026.12.12", "v2.10.0" &gt; "2.9.9".</summary>
    internal static int CompareVersions(string a, string b)
    {
        var pa = Regex.Matches(a, @"\d+").Select(m => long.Parse(m.Value)).ToArray();
        var pb = Regex.Matches(b, @"\d+").Select(m => long.Parse(m.Value)).ToArray();
        for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            long x = i < pa.Length ? pa[i] : 0, y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    // ---- Durum ve tanı ----

    private sealed class ToolState
    {
        public Dictionary<string, DateTime> LastCheck { get; set; } = [];
        public string? FfmpegSum { get; set; }
    }

    private ToolState LoadState()
    {
        try
        {
            if (File.Exists(StatePath))
                return JsonSerializer.Deserialize<ToolState>(File.ReadAllText(StatePath)) ?? new();
        }
        catch
        {
        }
        return new();
    }

    private void SaveState(ToolState state)
    {
        try
        {
            Directory.CreateDirectory(ToolsDir);
            File.WriteAllText(StatePath, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }

    private void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(ToolsDir);
            File.AppendAllText(Path.Combine(ToolsDir, "guncelleme.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}\n");
        }
        catch
        {
        }
        Logged?.Invoke(message);
    }

    /// <summary>Tanı raporu için: kurulu sürümler ve son denetim zamanları.</summary>
    public async Task<string> DescribeAsync(CancellationToken ct = default)
    {
        async Task<string> Version(bool has, string exe, string args)
        {
            if (!has) return "kurulu değil";
            try { return (await RunAsync(exe, args, ct)).Split('\n')[0].Trim(); }
            catch (Exception ex) { return "çalıştırılamadı: " + ex.Message; }
        }
        var state = LoadState();
        var lines = new List<string>
        {
            $"yt-dlp : {await Version(HasYtDlp, YtDlpPath, "--version")}",
            $"Deno   : {await Version(HasDeno, DenoPath, "--version")}",
            $"ffmpeg : {await Version(HasFfmpeg, Path.Combine(FfmpegDir, "ffmpeg.exe"), "-hide_banner -version")}",
            "Son denetim: " + (state.LastCheck.Count == 0
                ? "hiç"
                : string.Join(", ", state.LastCheck.Select(kv => $"{kv.Key} {kv.Value:yyyy-MM-dd HH:mm}"))),
        };
        var log = Path.Combine(ToolsDir, "guncelleme.log");
        if (File.Exists(log))
        {
            lines.Add("Güncelleme kaydı (son 15 satır):");
            lines.AddRange(File.ReadLines(log).TakeLast(15).Select(l => "  " + l));
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static async Task<string> RunAsync(string exe, string args, CancellationToken ct)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var output = await p.StandardOutput.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return output;
    }
}
