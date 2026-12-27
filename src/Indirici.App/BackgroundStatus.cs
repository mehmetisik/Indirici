using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Shell;
using System.Windows.Threading;
using Indirici.Core;

namespace Indirici.App;

/// <summary>
/// Pencereye bakılmazken de gereken işler: indirme sürerken bilgisayarı uyutmamak, görev çubuğundaki ilerleme,
/// saatin yanındaki simge, "indirme bitti" bildirimi. Durum değişikliği olaylarıyla çalışır; pencere küçükken ve yalnız indirme varken
/// 5 saniyede bir görev çubuğu güncellenir (liste yenilenmez).
/// </summary>
internal sealed class BackgroundStatus : IDisposable
{
    /// <summary>İnternet bundan uzun süre gelmezse bilgisayarın uyumasına izin verilir.</summary>
    private static readonly TimeSpan AwakeWhileWaiting = TimeSpan.FromMinutes(30);

    private readonly MainWindow _window;
    private readonly DownloadManager _manager;
    private readonly TaskbarItemInfo _taskbar = new();
    private readonly DispatcherTimer _slowTimer;
    private readonly DispatcherTimer _notifyTimer;
    private readonly List<(string Name, string? Error)> _finished = [];
    private TrayNotification? _notification;
    private DateTime? _waitingSince;
    private bool _awake;
    private bool _disposed;

    public BackgroundStatus(MainWindow window, DownloadManager manager)
    {
        _window = window;
        _manager = manager;
        window.TaskbarItemInfo = _taskbar;
        _slowTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
        _slowTimer.Tick += (_, _) => Update();
        // Aynı anda biten birkaç indirme tek bildirimde toplanır.
        _notifyTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _notifyTimer.Tick += (_, _) => Notify();

        manager.TaskChanged += OnTaskChanged;
        manager.TaskRemoved += OnTaskRemoved;
    }

    private void OnTaskRemoved(DownloadTask task) => _window.Dispatcher.BeginInvoke(Update);

    /// <summary>Arka plan iş parçacığından gelir; durum burada, değişmeden okunur.</summary>
    private void OnTaskChanged(DownloadTask task)
    {
        var status = task.Status;
        bool failed = status == DownloadStatus.Failed && !task.WaitingForConnection;
        var error = failed ? task.Error ?? "Bilinmeyen hata" : null;
        _window.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            Update();
            if (status != DownloadStatus.Completed && !failed) return;
            _finished.Add((task.DisplayName, error));
            _notifyTimer.Start();
        });
    }

    private void Update()
    {
        if (_disposed) return;
        var tasks = _manager.Tasks;
        bool running = tasks.Any(t => t.Status is DownloadStatus.Probing or DownloadStatus.Downloading);
        bool waiting = tasks.Any(t => t.WaitingForConnection);
        _waitingSince = waiting && !running ? _waitingSince ?? DateTime.UtcNow : null;

        KeepAwake(running || _waitingSince is { } since && DateTime.UtcNow - since < AwakeWhileWaiting);
        UpdateTaskbar(tasks);
        if (running || waiting) _slowTimer.Start();
        else _slowTimer.Stop();
    }

    // ---- Uyku ----

    /// <summary>Yalnız uyku engellenir; ekran her zamanki gibi kapanır. Windows bunu çağıran iş parçacığına bağlar: hep arayüzünki.</summary>
    private void KeepAwake(bool on)
    {
        if (on == _awake) return;
        _awake = on;
        SetThreadExecutionState(on ? EsContinuous | EsSystemRequired : EsContinuous);
    }

    // ---- Saatin yanı ----

    private TrayNotification Tray => _notification ??= new TrayNotification(_window, _window.ShowAndActivate, _window.ExitWithoutAsking);

    /// <summary>Pencere gizlenmeden önce çağrılır. false: simge konamadı, pencere gizlenmemeli.</summary>
    public bool ShowInTray()
    {
        if (_disposed || !Tray.Pin()) return false;
        UpdateTaskbar();
        return true;
    }

    public void LeaveTray() => _notification?.Unpin();

    // ---- Görev çubuğu ----

    public void UpdateTaskbar() => UpdateTaskbar(_manager.Tasks);

    private void UpdateTaskbar(IReadOnlyList<DownloadTask> tasks)
    {
        if (_disposed) return;
        var active = tasks.Where(t => t.Status is DownloadStatus.Probing or DownloadStatus.Downloading || t.WaitingForConnection).ToList();
        var sized = active.Where(t => t.TotalSize > 0).ToList();
        var state = active.Count == 0 ? TaskbarItemProgressState.None
            : active.All(t => t.WaitingForConnection) ? TaskbarItemProgressState.Paused // sarı: internet bekleniyor
            : sized.Count == 0 ? TaskbarItemProgressState.Indeterminate
            : TaskbarItemProgressState.Normal;
        double value = sized.Count == 0 ? 0 : Math.Clamp(sized.Sum(t => (double)t.Downloaded) / sized.Sum(t => (double)t.TotalSize), 0, 1);

        if (_taskbar.ProgressState != state) _taskbar.ProgressState = state;
        if (Math.Abs(_taskbar.ProgressValue - value) >= 0.005) _taskbar.ProgressValue = value;
        _notification?.SetTip(active.Count == 0 ? "İndirici"
            : state == TaskbarItemProgressState.Paused ? "İndirici — internet bekleniyor"
            : $"İndirici — {active.Count} indirme sürüyor" + (sized.Count > 0 ? $", %{value * 100:0}" : ""));
    }

    // ---- Bildirim ----

    private void Notify()
    {
        _notifyTimer.Stop();
        var finished = _finished.ToList();
        _finished.Clear();
        if (_disposed || finished.Count == 0 || _window.IsActive) return; // kullanıcı zaten listeye bakıyor

        var failed = finished.Where(f => f.Error is not null).ToList();
        int done = finished.Count - failed.Count;
        string title, text;
        if (finished.Count == 1)
        {
            title = done == 1 ? "İndirme bitti" : "İndirme tamamlanamadı";
            text = failed.Count == 1 ? failed[0].Name + "\n" + failed[0].Error : finished[0].Name;
        }
        else
        {
            title = failed.Count == 0 ? $"{done} indirme bitti"
                : done == 0 ? $"{failed.Count} indirme tamamlanamadı"
                : $"{done} indirme bitti, {failed.Count} tanesi tamamlanamadı";
            text = string.Join("\n", finished.Take(4).Select(f => f.Name));
        }
        Tray.Show(title, text, isError: done == 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        KeepAwake(false);
        _disposed = true;
        _manager.TaskChanged -= OnTaskChanged;
        _manager.TaskRemoved -= OnTaskRemoved;
        _slowTimer.Stop();
        _notifyTimer.Stop();
        _notification?.Dispose();
        _taskbar.ProgressState = TaskbarItemProgressState.None;
    }

    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}