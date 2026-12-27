using System.Reflection;
using System.Windows;

namespace Indirici.App;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = "Sürüm " + Assembly.GetExecutingAssembly().GetName().Version?.ToString(3);
    }
}
