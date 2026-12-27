using System.IO;
using System.Windows;

namespace Indirici.App;

/// <summary>Bitmiş indirme kaldırılırken: yalnız listeden mi, diskten de mi? DialogResult true ise seçim yapılmıştır.</summary>
public partial class RemoveWindow : Window
{
    public bool DeleteFiles { get; private set; }

    /// <param name="completed">Kaldırılacak bitmiş indirmeler (en az bir tane).</param>
    /// <param name="unfinishedWarning">Seçimde bitmemiş indirme de varsa ne kaybedileceği; yoksa null.</param>
    public RemoveWindow(List<DownloadItem> completed, string? unfinishedWarning)
    {
        InitializeComponent();
        var what = completed.Count == 1 ? completed[0].FileName : $"Tamamlanmış {completed.Count} indirme kaldırılacak.";
        bool anyFile = completed.Any(i => File.Exists(i.Task.FilePath));
        var question = anyFile
            ? "Yalnız listeden mi kaldırılsın, dosya diskten de silinsin mi?\nDiskten silinen dosya geri getirilemez."
            : "Dosya diskte zaten yok; yalnız listeden kaldırılabilir.";
        MessageText.Text = $"{what}\n\n{question}" + (unfinishedWarning is null ? "" : $"\n\n{unfinishedWarning}");
        DiskButton.IsEnabled = anyFile;
        // Enter'a yanlışlıkla basmak hiçbir şey sildirmez: yarım indirme de seçiliyse varsayılan "Vazgeç"tir.
        (unfinishedWarning is null ? ListButton : CancelButton).IsDefault = true;
    }

    private void List_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Disk_Click(object sender, RoutedEventArgs e)
    {
        DeleteFiles = true;
        DialogResult = true;
    }
}
