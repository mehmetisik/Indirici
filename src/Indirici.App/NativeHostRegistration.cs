using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace Indirici.App;

/// <summary>
/// Tarayıcılara "İndirici köprüsü"nü tanıtır (Native Messaging). Yalnız geçerli kullanıcı için (HKCU),
/// yönetici izni gerekmez. Uygulama her açılışta yeniden kaydeder; klasör taşınsa da yol güncel kalır.
/// </summary>
public static class NativeHostRegistration
{
    public const string HostName = "com.indirici.host";

    /// <summary>extension/manifest.json içindeki "key" alanından türeyen sabit eklenti kimliği.</summary>
    public const string ExtensionId = "phnpfjnkpkoppbnnbbnjkggiappcijnj";

    private static readonly string[] BrowserKeys =
    [
        @"Software\Google\Chrome\NativeMessagingHosts\",
        @"Software\Microsoft\Edge\NativeMessagingHosts\",
        @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\",
        @"Software\Chromium\NativeMessagingHosts\",
    ];

    public static void Register()
    {
        var hostExe = Path.Combine(AppContext.BaseDirectory, "Indirici.Host.exe");
        if (!File.Exists(hostExe)) return;

        Directory.CreateDirectory(AppSettings.DataFolder);
        var manifestPath = Path.Combine(AppSettings.DataFolder, "native-host.json");
        var manifest = new
        {
            name = HostName,
            description = "İndirici masaüstü uygulaması köprüsü",
            path = hostExe,
            type = "stdio",
            allowed_origins = new[] { $"chrome-extension://{ExtensionId}/" },
        };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

        foreach (var key in BrowserKeys)
        {
            using var k = Registry.CurrentUser.CreateSubKey(key + HostName);
            k.SetValue("", manifestPath);
        }
    }
}
