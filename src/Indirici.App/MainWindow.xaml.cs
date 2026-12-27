using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Indirici.Core;

namespace Indirici.App;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly DownloadManager _manager;
    private readonly ObservableCollection<DownloadItem> _items = [];
    private readonly DispatcherTimer _timer;
    private readonly BackgroundStatus _background;
    private string? _lastClipboardUrl;
    private bool _shutdownDone;
    private bool _exitConfirmed;
    private bool _asking;

    public MainWindow(DownloadManager manager, AppSettings settings)
    {
        InitializeComponent();
        _manager = manager;
        _settings = settings;
        DownloadsGrid.ItemsSource = _items;

        // Olaylar arka plan iş parçacıklarından gelir; arayüze aktar.
        _manager.TaskAdded += t => Dispatcher.BeginInvoke(() => _items.Insert(0, new DownloadItem(t)));
        _manager.TaskRemoved += t => Dispatcher.BeginInvoke(() =>
        {
            var item = _items.FirstOrDefault(i => i.Task == t);
            if (item is not null) _items.Remove(item);
        });
        // Düğmelerin durumu bir sonraki saniyeyi beklemesin. Seçim değişince de aynısı yapılır.
        _items.CollectionChanged += (_, _) => Dispatcher.BeginInvoke(RefreshAll, DispatcherPriority.Background);
        _manager.Load();
        _background = new BackgroundStatus(this, _manager);

        // Liste saniyede bir yenilenir; pencere görünmüyorsa (simge durumunda, gizli) hiç yenilenmez.
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => RefreshAll();
        IsVisibleChanged += (_, _) => UpdateTimer();
        StateChanged += (_, _) => UpdateTimer();
        UpdateTimer();
    }

    /// <summary>Tarayıcıdan indirme gelince ya da program ikinci kez açılınca pencereyi öne getirir.</summary>
    public void ShowAndActivate()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        _background.LeaveTray();
        Activate();
        // Windows başka uygulamanın öne geçmesini kısıtlar; kısa süreli "en üstte" bunu aşar.
        Topmost = true;
        Topmost = false;
    }

    private List<DownloadItem> SelectedItems => DownloadsGrid.SelectedItems.Cast<DownloadItem>().ToList();

    private void UpdateTimer()
    {
        bool visible = IsVisible && WindowState != WindowState.Minimized;
        if (visible && !_timer.IsEnabled)
        {
            RefreshAll();
            _timer.Start();
        }
        else if (!visible && _timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    private void RefreshAll()
    {
        foreach (var item in _items) item.Refresh();
        _background.UpdateTaskbar();

        var active = _items.Where(i => i.Task.Status == DownloadStatus.Downloading).ToList();
        var speed = Format.Speed(active.Sum(i => i.Task.Speed)); // birleştirme sırasında boş
        SummaryText.Text = $"{_items.Count} indirme"
            + (active.Count > 0 ? $"  •  {active.Count} etkin" : "")
            + (speed.Length > 0 ? $"  •  toplam {speed}" : "");
        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCommands();
    }

    /// <summary>O an işe yaramayan düğme ve menüler soluk görünür.</summary>
    private void UpdateCommands()
    {
        var selected = SelectedItems;
        bool any = selected.Count > 0;
        ResumeButton.IsEnabled = MenuResume.IsEnabled = CtxResume.IsEnabled = selected.Any(i => i.CanResume);
        PauseButton.IsEnabled = MenuPause.IsEnabled = CtxPause.IsEnabled = selected.Any(i => i.CanPause);
        RemoveButton.IsEnabled = MenuRemove.IsEnabled = CtxRemove.IsEnabled = any;
        MenuDelete.IsEnabled = CtxDelete.IsEnabled = any;
        MenuOpen.IsEnabled = CtxOpen.IsEnabled = selected.Count == 1 && selected[0].IsCompleted;
        MenuFolder.IsEnabled = CtxFolder.IsEnabled = selected.Count == 1;
        MenuCopy.IsEnabled = CtxCopy.IsEnabled = selected.Count == 1;
        ResumeAllButton.IsEnabled = MenuResumeAll.IsEnabled = _items.Any(i => i.CanResume);
        PauseAllButton.IsEnabled = MenuPauseAll.IsEnabled = _items.Any(i => i.CanPause);
        ClearButton.IsEnabled = MenuClear.IsEnabled = _items.Any(i => i.IsCompleted);
    }

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateCommands();
    private void Menu_Opened(object sender, RoutedEventArgs e) => UpdateCommands();
    private void Grid_ContextMenuOpening(object sender, ContextMenuEventArgs e) => UpdateCommands();

    // ---- Ekleme ----

    private void Add_Click(object sender, RoutedEventArgs e) => ShowAddDialog(ClipboardUrl(onlyNew: true) ?? "");

    private async void ShowAddDialog(string url)
    {
        var dialog = new SettingsWindow(_manager, _settings, url) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        url = dialog.Url;
        _lastClipboardUrl = url;

        try { await AddUrlAsync(url); }
        catch (Exception ex) { CrashLog.Write("URL ekleme", ex); }
    }

    /// <summary>
    /// Tarayıcıdan gelenlerle aynı ayrım (bkz. App.AddDownload): bilinen video siteleri → yt-dlp, .m3u8 → HLS motoru.
    /// Bilinmeyen adres dosya değil de web sayfasıysa sayfanın kendisi değil, içindeki video istenmiştir → yt-dlp.
    /// </summary>
    private async Task AddUrlAsync(string url)
    {
        string folder = _settings.DownloadFolder;
        int segments = _settings.Segments;
        var path = new Uri(url).AbsolutePath;
        if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            _manager.AddHls(url, folder, segments);
        else if (UrlHelper.IsVideoPage(url) || await IsWebPageAsync(url))
            _manager.AddStream(url, folder, segments);
        else
            _manager.Add(url, folder, segments);
    }

    private async Task<bool> IsWebPageAsync(string url)
    {
        SummaryText.Text = "Bağlantı denetleniyor…";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var probe = await HttpProbe.ProbeAsync(_manager.Http, url, new Dictionary<string, string>(), timeout.Token);
            return probe.ContentType is "text/html" or "application/xhtml+xml";
        }
        catch
        {
            return false; // Ulaşılamıyorsa listeye eklensin; hata "Açıklama" sütununda görünür.
        }
    }

    /// <summary>Panodaki bağlantı. onlyNew: az önce eklenen ya da buradan kopyalanan bağlantı yeniden önerilmez.</summary>
    private string? ClipboardUrl(bool onlyNew)
    {
        try
        {
            if (!Clipboard.ContainsText()) return null;
            var text = Clipboard.GetText().Trim();
            return SettingsWindow.IsHttpUrl(text) && !(onlyNew && text == _lastClipboardUrl) ? text : null;
        }
        catch
        {
            return null; // Pano başka bir uygulama tarafından kilitli olabilir.
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F1)
        {
            e.Handled = true;
            HelpWindow.Open(this);
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.N)
        {
            e.Handled = true;
            ShowAddDialog(ClipboardUrl(onlyNew: true) ?? "");
        }
        else if (e.Key == Key.V && ClipboardUrl(onlyNew: false) is { } url)
        {
            e.Handled = true;
            ShowAddDialog(url);
        }
    }

    private void Options_Click(object sender, RoutedEventArgs e) =>
        new SettingsWindow(_manager, _settings, null) { Owner = this }.ShowDialog();

    // ---- Liste işlemleri ----

    private void Resume_Click(object sender, RoutedEventArgs e) => Resume(SelectedItems);
    private void ResumeAll_Click(object sender, RoutedEventArgs e) => Resume(_items.Reverse().ToList()); // önce eklenen önce başlar

    private void Resume(List<DownloadItem> items)
    {
        foreach (var item in items) _manager.Resume(item.Task);
        RefreshAll();
    }

    private async void Pause_Click(object sender, RoutedEventArgs e) => await PauseAsync(SelectedItems);
    private async void PauseAll_Click(object sender, RoutedEventArgs e) => await PauseAsync(_items.ToList());

    private async Task PauseAsync(List<DownloadItem> items)
    {
        // Önce sıradakiler: çalışan durunca yerine sıradaki başlamasın.
        await Task.WhenAll(items.OrderBy(i => i.Task.Status == DownloadStatus.Queued ? 0 : 1)
            .Select(i => _manager.PauseAsync(i.Task)));
        RefreshAll();
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems;
        // Bitmemiş indirme kaldırılınca inen kısmı da silinir. Hiç başlayamadan hata vermiş olanda kaybedilecek bir şey yok.
        var unfinished = items.Where(i => i.CanPause || i.Task.Status == DownloadStatus.Paused || !i.IsCompleted && i.Task.Downloaded > 0).ToList();
        var completed = items.Where(i => i.IsCompleted).ToList();
        if (completed.Count > 0)
            await AskAndRemoveAsync(items, completed, unfinished);
        else if (unfinished.Count == 0 || Ask(DescribeLoss(unfinished) + "\n\nYine de kaldırılsın mı?", MessageBoxImage.Warning))
            await RemoveAsync(items, deleteFiles: false);
    }

    private async void RemoveAndDelete_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems;
        if (items.Count == 0 || !Ask($"{items.Count} indirme listeden kaldırılsın ve dosyaları silinsin mi?")) return;
        await RemoveAsync(items, deleteFiles: true);
    }

    private async void ClearCompleted_Click(object sender, RoutedEventArgs e)
    {
        var items = _items.Where(i => i.IsCompleted).ToList();
        if (items.Count > 0) await AskAndRemoveAsync(items, items, []);
    }

    /// <summary>Bitmiş indirme varsa: yalnız listeden mi, diskten de mi?</summary>
    private async Task AskAndRemoveAsync(List<DownloadItem> items, List<DownloadItem> completed, List<DownloadItem> unfinished)
    {
        var dialog = new RemoveWindow(completed, unfinished.Count > 0 ? DescribeLoss(unfinished) : null) { Owner = this };
        if (dialog.ShowDialog() == true) await RemoveAsync(items, dialog.DeleteFiles);
    }

    private async Task RemoveAsync(List<DownloadItem> items, bool deleteFiles)
    {
        await Task.WhenAll(items.Select(i => _manager.RemoveAsync(i.Task, deleteFiles)));
        if (!deleteFiles) return;
        // Dosya bir oynatıcıda açıksa silinemez; kullanıcı silindi sanmasın.
        var left = items.Where(i => i.IsCompleted && File.Exists(i.Task.FilePath)).Select(i => i.Task.FilePath!).ToList();
        if (left.Count == 0) return;
        MessageBox.Show(this, $"{left.Count} dosya silinemedi; başka bir programda açık olabilir. Listeden kaldırıldı, diskte duruyor:\n\n"
            + string.Join("\n", left.Take(10)) + (left.Count > 10 ? "\n…" : ""), "İndirici", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static string DescribeLoss(List<DownloadItem> items)
    {
        long bytes = items.Sum(i => i.Task.Downloaded);
        var lost = bytes > 0 ? $"İnen kısmı ({Format.Bytes(bytes)}) silinir ve geri getirilemez." : "Henüz bir şey inmedi.";
        return items.Count == 1
            ? $"Bu indirme henüz bitmedi:\n{items[0].FileName}\n{items[0].StatusText}\n\n{lost}"
            : $"Seçtiklerinin {items.Count} tanesi henüz bitmedi.\n\n{lost}";
    }

    /// <summary>Varsayılan yanıt "Hayır": Enter'a yanlışlıkla basmak bir şey sildirmez.</summary>
    private bool Ask(string question, MessageBoxImage image = MessageBoxImage.Question) =>
        MessageBox.Show(this, question, "İndirici", MessageBoxButton.YesNo, image, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItems.FirstOrDefault();
        if (item?.Task is not { Status: DownloadStatus.Completed, FilePath: { } path }) return;
        if (File.Exists(path))
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        else
            MessageBox.Show(this, "Dosya yerinde yok; silinmiş ya da taşınmış:\n" + path, "İndirici", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItems.FirstOrDefault();
        if (item is null) return;
        var path = item.Task.FilePath;
        if (item.IsCompleted && path is not null && File.Exists(path))
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        else if (Directory.Exists(item.Task.Folder))
            Process.Start("explorer.exe", $"\"{item.Task.Folder}\"");
    }

    private void OpenDownloads_Click(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(_settings.DownloadFolder))
            Process.Start("explorer.exe", $"\"{_settings.DownloadFolder}\"");
        else
            MessageBox.Show(this, "İndirme klasörü bulunamadı:\n" + _settings.DownloadFolder, "İndirici", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItems.FirstOrDefault();
        if (item is null) return;
        _lastClipboardUrl = item.Task.Url;
        try { Clipboard.SetText(item.Task.Url); } catch { }
    }

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        // Yeni ve büyük olan üstte; ad ve durum baştan sona.
        var path = (string)((MenuItem)sender).Tag;
        var direction = path is "Task.AddedAt" or "Task.TotalSize" ? ListSortDirection.Descending : ListSortDirection.Ascending;
        DownloadsGrid.Items.SortDescriptions.Clear();
        DownloadsGrid.Items.SortDescriptions.Add(new SortDescription(path, direction));
        foreach (var column in DownloadsGrid.Columns)
            column.SortDirection = column.SortMemberPath == path ? direction : null;
    }

    private void Grid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Başlığa ya da kaydırma çubuğuna çift tıklamak seçili dosyayı açmasın.
        if (ItemsControl.ContainerFromElement(DownloadsGrid, (DependencyObject)e.OriginalSource) is not DataGridRow) return;
        var item = SelectedItems.FirstOrDefault();
        if (item is null) return;
        if (item.IsCompleted)
            OpenFile_Click(sender, e);
        else if (item.CanResume)
            Resume([item]);
    }

    private void Grid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete) return;
        Remove_Click(sender, e);
        e.Handled = true;
    }

    private async void Report_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = await DiagnosticReport.CreateAsync(_manager, _settings);
            try { Clipboard.SetText(path); } catch { }
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            CrashLog.Write("Tanı raporu", ex);
            MessageBox.Show(this, "Rapor oluşturulamadı: " + ex.Message, "İndirici", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Help_Click(object sender, RoutedEventArgs e) => HelpWindow.Open(this);
    private void About_Click(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    // ---- Kapanış ----

    /// <summary>Menüdeki "Çıkış" sormadan kapatır; X düğmesi sorar.</summary>
    private void Exit_Click(object sender, RoutedEventArgs e) => ExitWithoutAsking();

    /// <summary>Saatin yanındaki simgenin menüsünden de çağrılır.</summary>
    public void ExitWithoutAsking()
    {
        _exitConfirmed = true;
        Close();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_shutdownDone) return;
        e.Cancel = true;
        if (!IsEnabled || _asking) return; // zaten kapanıyor ya da soruluyor
        // Closing olayı bitmeden pencere açılamaz ve Close() çağrılamaz; ikisi de olaydan sonraya bırakılır.
        if (_exitConfirmed) Dispatcher.BeginInvoke(ShutDown);
        else Dispatcher.BeginInvoke(AskExit);
    }

    private void AskExit()
    {
        if (_asking) return;
        _asking = true;
        try
        {
            var dialog = new ExitWindow(_items.Count(i => i.CanPause)) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            if (dialog.ExitChosen) ShutDown();
            else MoveToTray();
        }
        finally
        {
            _asking = false;
        }
    }

    /// <summary>Pencere görev çubuğundan kalkar, program saatin yanındaki simgede çalışır.</summary>
    private void MoveToTray()
    {
        if (!_background.ShowInTray())
        {
            WindowState = WindowState.Minimized; // simge konamadı: program ulaşılmaz kalmasın
            return;
        }
        foreach (var owned in OwnedWindows.Cast<Window>().ToList()) owned.Close(); // açık Yardım sayfası ortada kalmasın
        Hide();
    }

    /// <summary>İndirmeleri düzgünce duraklatır ki ilerleme kaydedilsin; sonra kapatır.</summary>
    private async void ShutDown()
    {
        if (!IsEnabled) return;
        IsEnabled = false;
        Title = "İndirici — kapatılıyor…";
        _timer.Stop();
        _background.Dispose();
        await _manager.ShutdownAsync();
        _shutdownDone = true;
        Close();
    }

    /// <summary>Windows kapanırken soru sorulmaz; ilerleme kısa sürede kaydedilir.</summary>
    public void OnWindowsShutdown()
    {
        try { Task.Run(_manager.ShutdownAsync).Wait(3000); } catch { }
        _shutdownDone = true;
    }
}
