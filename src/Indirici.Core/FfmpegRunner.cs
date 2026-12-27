using System.Diagnostics;
using System.Text;

namespace Indirici.Core;

/// <summary>ffmpeg'i yalnız kapsayıcı değiştirmek için çalıştırır (-c copy: yeniden kodlama yok, çok hafif).</summary>
internal static class FfmpegRunner
{
    /// <summary>Girdileri tek bir dosyada birleştirir. Başarısızsa ffmpeg'in son hata satırıyla IOException.</summary>
    public static async Task RemuxAsync(ToolManager tools, IReadOnlyList<string> inputs, string output, bool genPts, CancellationToken ct,
        IReadOnlyList<string>? maps = null)
    {
        var psi = new ProcessStartInfo(Path.Combine(tools.FfmpegDir, "ffmpeg.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        var a = psi.ArgumentList;
        foreach (var x in new[] { "-hide_banner", "-loglevel", "error", "-y" }) a.Add(x);
        if (genPts)
        {
            a.Add("-fflags");
            a.Add("+genpts");
        }
        foreach (var input in inputs)
        {
            a.Add("-i");
            a.Add(input);
        }
        if (maps is not null)
        {
            foreach (var m in maps)
            {
                a.Add("-map");
                a.Add(m);
            }
        }
        else if (inputs.Count == 1)
        {
            foreach (var x in new[] { "-map", "0:v?", "-map", "0:a?" }) a.Add(x);
        }
        else
        {
            // Her girdiden görüntü ve ses (hangisi varsa).
            for (int i = 0; i < inputs.Count; i++)
                foreach (var x in new[] { "-map", $"{i}:v?", "-map", $"{i}:a?" }) a.Add(x);
        }
        // "+faststart" kullanılmaz: bitmiş dosyayı baştan sona ikinci kez yazar (1,5 GB'lık videoda
        // saniyelerce disk ve işlemci). Yalnız web'den akış için gerekir; bilgisayarda oynatmayı etkilemez.
        foreach (var x in new[] { "-c", "copy" }) a.Add(x);
        a.Add(output);

        using var process = Process.Start(psi)!;
        // ffmpeg arka planda en düşük öncelikte: bilgisayarı kullanan kullanıcıyı yavaşlatmasın.
        CpuLimiter.Throttle(process);
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        await using (ct.Register(() => { try { process.Kill(true); } catch { } }))
            await process.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        if (process.ExitCode != 0 || !File.Exists(output))
        {
            var last = (await errors).Trim().Split('\n').LastOrDefault()?.Trim();
            if (last?.Contains("No space left", StringComparison.OrdinalIgnoreCase) == true)
            {
                try { File.Delete(output); } catch { }
                throw new DiskFullException(DiskSpace.FullMessage);
            }
            throw new IOException("Video birleştirilemedi" + (string.IsNullOrEmpty(last) ? "." : ": " + last));
        }
    }
}
