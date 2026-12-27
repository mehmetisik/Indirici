using System.Windows;

namespace Indirici.App;

/// <summary>Pencerenin X düğmesine basılınca: küçült mü, kapat mı? DialogResult true ise seçim yapılmıştır.</summary>
public partial class ExitWindow : Window
{
    public bool ExitChosen { get; private set; }

    public ExitWindow(int active)
    {
        InitializeComponent();
        MessageText.Text = active > 0
            ? $"{active} indirme sürüyor ya da sırada.\n\nKüçültürsen indirmeler saatin yanındaki simgede devam eder. Kapatırsan durur; programı yeniden açınca \"Devam Et\" ile kaldığı yerden sürer."
            : "Küçültürsen program saatin yanındaki simgede hazır bekler; açmak için simgeye tıkla.";
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        ExitChosen = true;
        DialogResult = true;
    }
}
