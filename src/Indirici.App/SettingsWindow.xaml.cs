using System.IO;
using System.Windows;
using Indirici.Core;
using Microsoft.Win32;

namespace Indirici.App;

/// <summary>
/// "URL Ekle" ve "Seçenekler" penceresi. Tamam'a basılınca ayarlar kaydedilir; Url doluysa çağıran indirmeyi başlatır.
/// </summary>
public partial class SettingsWindow : Window
{
    private static readonly int[] SegmentChoices = [1, 2, 4, 8, 16, 32];

    private sealed record Quality(string Label, int Height);

    private static readonly Quality[] QualityChoices =
    [
        new("720p", 720), new("1080p", 1080), new("1440p", 1440), new("4K", 2160), new("En yüksek", 0),
    ];

    private readonly AppSettings _settings;
    private readonly DownloadManager _manager;
    private readonly bool _adding;

    public string Url => UrlBox.Text.Trim();

    /// <param name="url">null: yalnız seçenekler. Değilse adres kutusu bununla açılır (boş olabilir).</param>
    public SettingsWindow(DownloadManager manager, AppSettings settings, string? url)
    {
        InitializeComponent();
        _manager = manager;
        _settings = settings;
        _adding = url is not null;

        Title = _adding ? "URL Ekle" : "Seçenekler";
        OkButton.Content = _adding ? "İndir" : "Kaydet";
        UrlLabel.Visibility = UrlBox.Visibility = _adding ? Visibility.Visible : Visibility.Collapsed;
        ConcurrentLabel.Visibility = ConcurrentBox.Visibility = _adding ? Visibility.Collapsed : Visibility.Visible;

        YouTubeLabel.Visibility = YouTubePanel.Visibility = _adding ? Visibility.Collapsed : Visibility.Visible;
        YouTubeBox.IsChecked = settings.YouTubeSession;
        // Click değil Checked: klavye ya da ekran okuyucuyla işaretlenince de uyarı atlanmasın.
        YouTubeBox.Checked += (_, _) => Dispatcher.BeginInvoke(ConfirmYouTube);

        UrlBox.Text = url ?? "";
        FolderBox.Text = settings.DownloadFolder;
        QualityBox.ItemsSource = QualityChoices;
        QualityBox.SelectedItem = QualityChoices.FirstOrDefault(q => q.Height == settings.MaxVideoHeight) ?? QualityChoices[1];
        SegmentsBox.ItemsSource = SegmentChoices;
        SegmentsBox.SelectedItem = SegmentChoices.Contains(settings.Segments) ? settings.Segments : 8;
        // settings.json elle değiştirilmişse oradaki değer de listede olsun, yoksa kaydedince kaybolur.
        ConcurrentBox.ItemsSource = Enumerable.Range(1, 8).Append(settings.MaxConcurrent).Distinct().Order().ToList();
        ConcurrentBox.SelectedItem = settings.MaxConcurrent;

        Loaded += (_, _) =>
        {
            if (!_adding) return;
            UrlBox.Focus();
            UrlBox.SelectAll();
        };
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "İndirme klasörünü seçin",
            InitialDirectory = Directory.Exists(FolderBox.Text) ? FolderBox.Text : null,
        };
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    /// <summary>Açarken riskler gösterilir; varsayılan yanıt "Hayır". Kapatırken sorulmaz.</summary>
    private void ConfirmYouTube()
    {
        if (YouTubeBox.IsChecked != true) return;
        const string risks =
            "Bu ayar açıkken YouTube indirmeyi engellerse program, tarayıcıdaki YouTube oturumunla bir kez daha dener.\n\n" +
            "RİSKLER\n" +
            "•  YouTube indirmeyi hesabınla ilişkilendirir. Hesabını geçici olarak kısıtlayabilir, düşük ihtimalle kapatabilir.\n" +
            "•  Çok sayıda videoyu art arda indirmek riski artırır.\n" +
            "•  Google hesabın kapanırsa ona bağlı diğer hizmetler de (Gmail, Drive, Fotoğraflar) etkilenebilir.\n\n" +
            "ÖNERİ\n" +
            "•  Tarayıcıda YouTube'a ana hesabınla değil, ikinci bir hesapla giriş yap.\n" +
            "•  İhtiyacın bitince ayarı kapat.\n\n" +
            "Oturum bilgin yalnız YouTube'a gönderilir ve indirme bitince silinir. Engeli aşacağı kesin değildir.\n\n" +
            "Riskleri kabul edip açmak istiyor musun?";
        if (MessageBox.Show(this, risks, "İndirici — YouTube oturumu", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            YouTubeBox.IsChecked = false;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (_adding && !IsHttpUrl(Url))
        {
            Warn("Geçerli bir http veya https adresi girin.");
            UrlBox.Focus();
            return;
        }

        var folder = FolderBox.Text.Trim();
        try
        {
            if (!Path.IsPathFullyQualified(folder)) throw new IOException("Klasörün tam yolunu yazın (örneğin D:\\İndirilenler).");
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            Warn($"Klasör kullanılamıyor:\n{ex.Message}");
            FolderBox.Focus();
            return;
        }

        _settings.DownloadFolder = folder;
        if (QualityBox.SelectedItem is Quality q) _settings.MaxVideoHeight = _manager.MaxVideoHeight = q.Height;
        if (SegmentsBox.SelectedItem is int s) _settings.Segments = s;
        if (ConcurrentBox.SelectedItem is int c) _settings.MaxConcurrent = _manager.MaxConcurrent = c;
        if (!_adding)
        {
            _settings.YouTubeSession = _manager.YouTubeSession = YouTubeBox.IsChecked == true;
            _manager.Save(); // kapatıldıysa listedeki YouTube oturum bilgileri diskten silinsin
        }
        _settings.Save();
        DialogResult = true;
    }

    private void Warn(string message) =>
        MessageBox.Show(this, message, "İndirici", MessageBoxButton.OK, MessageBoxImage.Warning);

    public static bool IsHttpUrl(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
