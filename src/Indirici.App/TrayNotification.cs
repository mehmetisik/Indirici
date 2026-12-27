using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Indirici.App;

/// <summary>
/// Saatin yanındaki simge ve Windows bildirimi. Pencere gizliyken (X › küçült) simge sürekli durur (Pin); pencere
/// açıkken yalnız bildirim süresince görünür. Bildirime ya da simgeye tıklanınca pencere açılır, sağ tıkta menü çıkar.
/// </summary>
internal sealed class TrayNotification : IDisposable
{
    private const int CallbackMessage = 0x8000 + 19; // WM_APP + 19
    private const int BalloonClicked = 0x405, IconClicked = 0x202, IconRightClicked = 0x205;
    private const int MenuOpen = 1, MenuExit = 2;
    private const uint Add = 0, Modify = 1, Delete = 2;
    private const uint FlagMessage = 1, FlagIcon = 2, FlagTip = 4, FlagInfo = 0x10;
    private const uint InfoError = 3, InfoUserIcon = 4, InfoLargeIcon = 0x20;

    private readonly IntPtr _hwnd;
    private readonly HwndSource _source;
    private readonly Action _clicked, _exit;
    /// <summary>Gezgin yeniden başlarsa simgeler silinir ve bu ileti yayınlanır; simge yeniden konmazsa gizli pencereye ulaşılamaz.</summary>
    private readonly int _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly DispatcherTimer _hideTimer;
    private readonly IntPtr _smallIcon, _largeIcon;
    private bool _visible, _pinned, _menuOpen;
    private string _tip = "İndirici";

    public TrayNotification(Window window, Action clicked, Action exit)
    {
        _exit = exit;
        _clicked = clicked;
        _hwnd = new WindowInteropHelper(window).Handle;
        _source = HwndSource.FromHwnd(_hwnd)!;
        _source.AddHook(OnMessage);
        ExtractIconEx(Environment.ProcessPath!, 0, out _largeIcon, out _smallIcon, 1);
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _hideTimer.Tick += (_, _) => { _hideTimer.Stop(); if (!_pinned) Hide(); };
    }

    /// <summary>Simgeyi sürekli gösterir. false: Windows simgeyi kabul etmedi, pencere gizlenmemeli.</summary>
    public bool Pin()
    {
        _pinned = PutIcon();
        return _pinned;
    }

    /// <summary>Pencere yeniden açıldı: simge kalkar.</summary>
    public void Unpin()
    {
        if (!_pinned) return;
        _pinned = false;
        Hide();
    }

    /// <summary>Fareyle üzerine gelince çıkan yazı.</summary>
    public void SetTip(string tip)
    {
        if (tip == _tip) return;
        _tip = tip;
        if (_pinned) PutIcon();
    }

    private bool PutIcon()
    {
        var data = Data(FlagMessage | FlagIcon | FlagTip);
        data.CallbackMessage = CallbackMessage;
        data.Icon = _smallIcon;
        data.Tip = Cut(_tip, 127);
        // TaskbarCreated ekran ölçeği değişince de gelir; o zaman simge hâlâ yerindedir ve Add başarısız olur.
        return _visible = Shell_NotifyIcon(_visible ? Modify : Add, ref data) || Shell_NotifyIcon(_visible ? Add : Modify, ref data);
    }

    public void Show(string title, string text, bool isError)
    {
        var data = Data(FlagMessage | FlagIcon | FlagTip | FlagInfo);
        data.CallbackMessage = CallbackMessage;
        data.Icon = _smallIcon;
        data.Tip = Cut(_tip, 127);
        data.InfoTitle = Cut(title, 63);
        data.Info = Cut(text, 255);
        data.InfoFlags = isError ? InfoError : InfoUserIcon | InfoLargeIcon;
        data.BalloonIcon = _largeIcon;
        _visible = Shell_NotifyIcon(_visible ? Modify : Add, ref data);
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void Hide()
    {
        _hideTimer.Stop();
        if (!_visible) return;
        _visible = false;
        var data = Data(0);
        Shell_NotifyIcon(Delete, ref data);
    }

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage && (int)lParam is BalloonClicked or IconClicked)
        {
            handled = true;
            if (!_pinned) Hide(); // sürekli duruyorsa pencere açılınca kalkar (Unpin)
            _clicked();
        }
        else if (msg == CallbackMessage && (int)lParam == IconRightClicked)
        {
            handled = true;
            ShowMenu();
        }
        else if (msg == _taskbarCreated && _pinned)
        {
            _visible = false;
            PutIcon();
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        if (_menuOpen) return;
        _menuOpen = true;
        var menu = CreatePopupMenu();
        try
        {
            AppendMenu(menu, 0, MenuOpen, "İndirici'yi aç");
            AppendMenu(menu, 0x800, 0, null); // ayraç
            AppendMenu(menu, 0, MenuExit, "Çıkış");
            SetMenuDefaultItem(menu, MenuOpen, 0);
            GetCursorPos(out var at);
            SetForegroundWindow(_hwnd); // yoksa başka yere tıklayınca menü kapanmaz
            int chosen = TrackPopupMenu(menu, 0x100 | 0x2, at.X, at.Y, 0, _hwnd, IntPtr.Zero); // seçilen komutu döndürür
            if (chosen == MenuOpen) _clicked();
            else if (chosen == MenuExit) _exit();
        }
        finally
        {
            DestroyMenu(menu);
            _menuOpen = false;
        }
    }

    public void Dispose()
    {
        _pinned = false;
        Hide();
        _source.RemoveHook(OnMessage);
        if (_smallIcon != IntPtr.Zero) DestroyIcon(_smallIcon);
        if (_largeIcon != IntPtr.Zero) DestroyIcon(_largeIcon);
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    private NotifyIconData Data(uint flags) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = _hwnd,
        Id = 1,
        Flags = flags,
        Tip = "", Info = "", InfoTitle = "",
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid ItemId;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "ExtractIconExW")]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);
    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, nint id, string? text);
    [DllImport("user32.dll")]
    private static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPosition);
    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
}