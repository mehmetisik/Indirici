using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Indirici.Core;

namespace Indirici.App;

/// <summary>
/// "Tanı raporu": bir sorunu (bir insana ya da yapay zekaya) anlatmak için gereken her şey tek bir metin
/// dosyasında: sürümler, ayarlar, araçların güncelleme kaydı, beklenmeyen hatalar ve başarısız indirmelerin
/// yt-dlp kayıtları. Çerezler ve oturum başlıkları rapora YAZILMAZ.
/// Dosya: %LocalAppData%\Indirici\tani-raporu.txt
/// </summary>
public static class DiagnosticReport
{
    public static async Task<string> CreateAsync(DownloadManager manager, AppSettings settings)
    {
        var sb = new StringBuilder();
        sb.AppendLine("İNDİRİCİ TANI RAPORU");
        sb.AppendLine($"Oluşturulma : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("Bu raporu kaynak kodla birlikte yapay zekaya verin; önce AGENTS.md dosyasını okumasını isteyin.");
        sb.AppendLine();

        sb.AppendLine("== Sistem ==");
        var asm = Assembly.GetExecutingAssembly();
        sb.AppendLine($"Uygulama    : {asm.GetName().Version} (derleme {File.GetLastWriteTime(asm.Location):yyyy-MM-dd HH:mm})");
        sb.AppendLine($"Konum       : {AppContext.BaseDirectory}");
        sb.AppendLine($"Windows     : {RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}");
        sb.AppendLine($".NET        : {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"İşlemci     : {Environment.ProcessorCount} mantıksal çekirdek");
        sb.AppendLine($"İpc sürümü  : {Ipc.Version}");
        sb.AppendLine();

        sb.AppendLine("== Ayarlar ==");
        sb.AppendLine($"İndirme klasörü: {settings.DownloadFolder}");
        sb.AppendLine($"Bağlantı: {settings.Segments}, aynı anda: {settings.MaxConcurrent}, kalite sınırı: {settings.MaxVideoHeight}, işlemci tavanı: %{settings.CpuLimitPercent}, YouTube oturumu: {(settings.YouTubeSession ? "açık" : "kapalı")}");
        sb.AppendLine();

        sb.AppendLine("== Araçlar ==");
        if (manager.Tools is { } tools)
        {
            try { sb.AppendLine(await tools.DescribeAsync()); }
            catch (Exception ex) { sb.AppendLine("Okunamadı: " + ex.Message); }
        }
        sb.AppendLine();

        sb.AppendLine("== Beklenmeyen hatalar (hata.log, son 60 satır) ==");
        sb.AppendLine(Tail(CrashLog.FilePath, 60) ?? "(yok)");
        sb.AppendLine();

        var tasks = manager.Tasks;
        sb.AppendLine($"== İndirmeler: {tasks.Count} ==");
        foreach (var g in tasks.GroupBy(t => t.Status))
            sb.AppendLine($"  {g.Key}: {g.Count()}");
        sb.AppendLine();

        var failed = tasks.Where(t => t.Status == DownloadStatus.Failed).OrderByDescending(t => t.AddedAt).Take(8).ToList();
        sb.AppendLine($"== Başarısız indirmeler (en yeni {failed.Count}) ==");
        var logDir = Path.Combine(AppSettings.DataFolder, "logs");
        foreach (var t in failed)
        {
            sb.AppendLine($"--- {t.AddedAt:yyyy-MM-dd HH:mm}  [{t.Kind}]  {t.DisplayName}");
            sb.AppendLine($"Adres : {t.Url}");
            sb.AppendLine($"Hata  : {t.Error}");
            if (t.LastException is { } ex) sb.AppendLine($"İstisna: {ex.GetType().Name}: {ex.Message}");
            var log = Tail(Path.Combine(logDir, $"{t.Id}.log"), 40);
            if (log is not null)
            {
                sb.AppendLine("yt-dlp kaydı (son 40 satır):");
                sb.AppendLine(log);
            }
            sb.AppendLine();
        }

        Directory.CreateDirectory(AppSettings.DataFolder);
        var path = Path.Combine(AppSettings.DataFolder, "tani-raporu.txt");
        await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(true));
        return path;
    }

    private static string? Tail(string path, int lines)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            var all = reader.ReadToEnd().Split('\n');
            return string.Join("\n", all.TakeLast(lines)).TrimEnd();
        }
        catch
        {
            return null;
        }
    }
}
