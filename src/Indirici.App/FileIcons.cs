using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Indirici.App;

/// <summary>Uzantıya göre Windows'un dosya simgesi. Dosyaya hiç dokunulmaz; her uzantı bir kez sorulur.</summary>
internal static class FileIcons
{
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? Get(string fileName)
    {
        string ext;
        try { ext = Path.GetExtension(fileName); }
        catch { ext = ""; }
        return Cache.GetOrAdd(ext, Load);
    }

    private static ImageSource? Load(string ext)
    {
        const uint FileAttributeNormal = 0x80, IconSmallUseAttributes = 0x100 | 0x1 | 0x10;
        var info = new ShFileInfo();
        if (SHGetFileInfo("dosya" + ext, FileAttributeNormal, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), IconSmallUseAttributes) == 0
            || info.Icon == 0)
            return null;
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
        finally
        {
            DestroyIcon(info.Icon);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public nint Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(string path, uint attributes, ref ShFileInfo info, uint size, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
}
