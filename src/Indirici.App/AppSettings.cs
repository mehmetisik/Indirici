using System.IO;
using System.Text.Json;

namespace Indirici.App;

public sealed class AppSettings
{
    /// <summary>Deneme kopyası: INDIRICI_VERI ortam değişkeni verilirse veriler o klasörde durur, asıl programa dokunulmaz.</summary>
    public static readonly string? TestFolder = Environment.GetEnvironmentVariable("INDIRICI_VERI") is { Length: > 0 } f ? f : null;

    public static readonly string DataFolder = TestFolder ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Indirici");

    private static string SettingsFile => Path.Combine(DataFolder, "settings.json");

    public string DownloadFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public int Segments { get; set; } = 8;
    public int MaxConcurrent { get; set; } = 3;
    /// <summary>Video kalitesi sınırı (0: en yüksek). 1080p hem dosya boyutunu hem işlemci yükünü düşük tutar.</summary>
    public int MaxVideoHeight { get; set; } = 1080;
    /// <summary>YouTube engellerse tarayıcıdaki oturum kullanılsın (hesap riski var; açarken uyarılır).</summary>
    public bool YouTubeSession { get; set; }
    /// <summary>
    /// Program ve başlattığı araçlar toplamda işlemcinin en fazla yüzde kaçını kullanabilir (0: sınır yok).
    /// Bilgisayarı yormamak için varsayılan düşük; indirme hızını çoğu zaman etkilemez.
    /// </summary>
    public int CpuLimitPercent { get; set; } = 15;
    public DateTime LastToolUpdate { get; set; }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsFile)) ?? new();
        }
        catch
        {
        }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            File.WriteAllText(SettingsFile, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }
}
