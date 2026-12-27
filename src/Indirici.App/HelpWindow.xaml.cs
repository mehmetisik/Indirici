using System.Windows;

namespace Indirici.App;

/// <summary>"Nasıl kullanılır?" Ana pencereyi kilitlemez: okurken adımlar denenebilir.</summary>
public partial class HelpWindow : Window
{
    private static HelpWindow? _current;

    private HelpWindow() => InitializeComponent();

    public static void Open(Window owner)
    {
        if (_current is null)
        {
            _current = new HelpWindow { Owner = owner };
            _current.Closed += (_, _) => _current = null;
            _current.Show();
        }
        _current.Activate();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
