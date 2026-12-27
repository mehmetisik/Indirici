using System.IO;

namespace Indirici.App;

/// <summary>Beklenmeyen hataların kaydı: %LocalAppData%\Indirici\hata.log (en fazla ~200 KB tutulur).</summary>
public static class CrashLog
{
    public static string FilePath => Path.Combine(AppSettings.DataFolder, "hata.log");

    public static void Write(string where, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.DataFolder);
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 200_000)
                File.Move(FilePath, FilePath + ".eski", overwrite: true);
            File.AppendAllText(FilePath, $"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss} [{where}]\n{ex}\n\n");
        }
        catch
        {
        }
    }
}
