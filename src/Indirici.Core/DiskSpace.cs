namespace Indirici.Core;

/// <summary>Diskte yer yok. IOException değildir: yeniden denemek işe yaramaz, kullanıcının yer açması gerekir.</summary>
public sealed class DiskFullException(string message) : Exception(message);

/// <summary>Disk dolmadan önce durmak için boş yer denetimi.</summary>
internal static class DiskSpace
{
    /// <summary>Windows'un rahat çalışması için hep boş bırakılan pay.</summary>
    private const long Reserve = 200L * 1024 * 1024;

    /// <summary>Klasörün sürücüsünde bu kadar yer (ve pay) yoksa DiskFullException. Ağ klasöründe denetlenemez.</summary>
    public static void Ensure(string folder, long needed)
    {
        if (Check(folder, needed) is { } problem) throw new DiskFullException(problem);
    }

    /// <summary>Yer yetiyorsa null, yetmiyorsa kullanıcıya gösterilecek açıklama.</summary>
    public static string? Check(string folder, long needed)
    {
        if (needed <= 0 || Root(folder) is not { } root) return null;
        long free;
        try { free = new DriveInfo(root).AvailableFreeSpace; }
        catch { return null; }
        if (free >= needed + Reserve) return null;
        return $"Diskte yer yetmiyor: {root.TrimEnd('\\')} sürücüsünde {Format.Bytes(needed + Reserve)} gerekli, {Format.Bytes(free)} boş. " +
               "Yer açıp \"Devam Et\"e basın.";
    }

    public static bool IsFull(Exception ex) =>
        ex is IOException && (ex.HResult & 0xFFFF) is 0x70 or 0x27; // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL

    public const string FullMessage = "Disk doldu. Yer açıp \"Devam Et\"e basın.";

    public static bool SameDrive(string a, string b) => string.Equals(Root(a), Root(b), StringComparison.OrdinalIgnoreCase);

    private static string? Root(string folder)
    {
        try { return Path.GetPathRoot(Path.GetFullPath(folder)); }
        catch { return null; }
    }
}