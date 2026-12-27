using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using Indirici.Core;

namespace Indirici.App;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private readonly CancellationTokenSource _ipcCts = new();
    private MainWindow? _window;
    private AppSettings _settings = null!;
    private DownloadManager _manager = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Tek kopya: uygulama zaten açıksa onu öne getir ve çık.
        _singleInstance = new Mutex(true, @"Local\Indirici-" + Environment.UserName + (AppSettings.TestFolder is null ? "" : "-deneme"), out bool isFirst);
        if (!isFirst)
        {
            if (AppSettings.TestFolder is not null) { Shutdown(); return; }
            try
            {
                Task.Run(() => Ipc.SendAsync(new JsonObject { ["type"] = "show" }, 3000)).Wait(5000);
            }
            catch
            {
            }
            Shutdown();
            return;
        }

        CatchUnhandledErrors();
        _settings = AppSettings.Load();
        // Bilgisayarı yormamak için: işlemci tavanı, verimlilik modu, düşük öncelik (araçlar da miras alır).
        CpuLimiter.LimitCurrentProcessTree(_settings.CpuLimitPercent);
        HttpDownloadTask.TempRoot = Path.Combine(AppSettings.DataFolder, "temp");
        _manager = new DownloadManager(Path.Combine(AppSettings.DataFolder, "downloads.json"))
        {
            MaxConcurrent = _settings.MaxConcurrent,
            MaxVideoHeight = _settings.MaxVideoHeight,
            YouTubeSession = _settings.YouTubeSession,
            ProtectSecret = SecretProtector.Protect,
            UnprotectSecret = SecretProtector.Unprotect,
        };
        var tools = new ToolManager(Path.Combine(AppSettings.DataFolder, "tools"), _manager.Http);
        tools.ConfirmDownload = message => Dispatcher.InvokeAsync(() =>
            MessageBox.Show(_window!, message, "İndirici — gerekli araçlar",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes).Task;
        _manager.Tools = tools;
        UpdateToolsInBackground(tools);

        _window = new MainWindow(_manager, _settings);
        MainWindow = _window;
        SessionEnding += (_, _) => _window.OnWindowsShutdown();
        _window.Show();

        if (AppSettings.TestFolder is not null) return; // deneme kopyası eklentiye bağlanmaz
        IpcServer.Start(HandleRequestAsync, _ipcCts.Token);
        try
        {
            NativeHostRegistration.Register();
        }
        catch
        {
            // Kayıt başarısız olsa da uygulama çalışır; yalnız tarayıcı eklentisi bağlanamaz.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _ipcCts.Cancel();
        if (_singleInstance is not null && _window is not null)
            _singleInstance.ReleaseMutex();
        base.OnExit(e);
    }

    /// <summary>Tarayıcı köprüsünden ya da ikinci kopyadan gelen istekler (arka plan iş parçacığında).</summary>
    private Task<JsonObject> HandleRequestAsync(JsonObject request)
    {
        var type = request["type"]?.GetValue<string>();
        switch (type)
        {
            case "ping":
                return Task.FromResult(new JsonObject { ["ok"] = true, ["app"] = true, ["version"] = Ipc.Version });

            case "show":
                Dispatcher.BeginInvoke(() => _window?.ShowAndActivate());
                return Task.FromResult(new JsonObject { ["ok"] = true });

            case "download":
                return Task.FromResult(AddDownload(request));

            default:
                return Task.FromResult(Ipc.Error("Bilinmeyen istek: " + type));
        }
    }

    private JsonObject AddDownload(JsonObject request)
    {
        var url = request["url"]?.GetValue<string>();
        if (url is null
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return Ipc.Error("Geçersiz adres.");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (request["headers"] is JsonObject h)
        {
            foreach (var (name, value) in h)
            {
                if (value is JsonValue v && v.TryGetValue<string>(out var s) && IsForwardableHeader(name))
                    headers[name] = s;
            }
        }

        // Oturum çerezleri alan adı bilgisiyle birlikte (yt-dlp'nin çerez dosyası için). Instagram gibi sitelerde
        // video bilgisi başka alt alan adlarından istenir; düz "Cookie" başlığı oralara gitmez.
        if (request["cookies"] is JsonArray cookies && CookieFile.FromJson(cookies) is { } cookieText)
            headers[CookieFile.HeaderKey] = cookieText;

        var suggestedName = request["fileName"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(suggestedName)) suggestedName = null;

        // "file": doğrudan dosya → kendi motorumuz. HLS akışı → kendi HLS motorumuz.
        // DASH, "page" (sayfa) ve YouTube → yt-dlp.
        var kind = request["kind"]?.GetValue<string>() ?? "file";
        var format = request["format"]?.GetValue<string>();
        DownloadTask task;
        if (kind == "hls" || kind == "stream" && string.Equals(format, "HLS", StringComparison.OrdinalIgnoreCase))
        {
            headers.Remove(CookieFile.HeaderKey);
            task = _manager.AddHls(url, _settings.DownloadFolder, _settings.Segments, headers, suggestedName);
        }
        else if (kind is "stream" or "page" || UrlHelper.IsYouTube(url))
        {
            if (UrlHelper.IsYouTube(url))
            {
                // YouTube oturumu yalnız kullanıcı izin verdiyse saklanır ve yalnız engellenince kullanılır (StreamDownloadTask).
                headers.Clear();
                if (_settings.YouTubeSession && request["cookies"] is JsonArray all && CookieFile.FromJson(all, "youtube.com") is { } session)
                    headers[CookieFile.HeaderKey] = session;
            }
            task = _manager.AddStream(url, _settings.DownloadFolder, _settings.Segments, headers, suggestedName);
        }
        else
        {
            headers.Remove(CookieFile.HeaderKey);
            task = _manager.Add(url, _settings.DownloadFolder, _settings.Segments, headers, suggestedName);
        }

        Dispatcher.BeginInvoke(() => _window?.ShowAndActivate());
        return new JsonObject { ["ok"] = true, ["id"] = task.Id.ToString(), ["fileName"] = task.DisplayName };
    }

    private System.Threading.Timer? _maintenanceTimer;

    /// <summary>
    /// Siteler sık değiştiği için araçlar kendiliğinden güncel tutulur (bkz. ToolManager.UpdateIfDueAsync):
    /// açılıştan 30 sn sonra (açılışı yavaşlatmasın) ve program açık kaldıkça 6 saatte bir.
    /// </summary>
    private void UpdateToolsInBackground(ToolManager tools)
    {
        _maintenanceTimer = new System.Threading.Timer(_ =>
        {
            _ = Task.Run(async () =>
            {
                try { await tools.UpdateIfDueAsync(); }
                catch { }
            });
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromHours(6));
    }

    /// <summary>Beklenmeyen hatalar %LocalAppData%\Indirici\hata.log dosyasına yazılır (tanı raporunda görünür).</summary>
    private void CatchUnhandledErrors()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            CrashLog.Write("Arayüz", e.Exception);
            e.Handled = true; // program kapanmasın; kullanıcı devam edebilir
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write("Genel", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write("Arka plan", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>Tarayıcıdan yalnız kimlik ve oturumla ilgili başlıklar alınır.</summary>
    private static bool IsForwardableHeader(string name)
    {
        var n = name.ToLowerInvariant();
        return n is "user-agent" or "cookie" or "referer" or "origin" or "accept" or "accept-language" or "authorization"
               || n.StartsWith("sec-ch-ua") || n.StartsWith("sec-fetch-");
    }
}
