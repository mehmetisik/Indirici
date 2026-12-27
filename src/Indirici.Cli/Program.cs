using Indirici.Core;

// Kullanım: Indirici.Cli <url> [klasör] [bağlantı sayısı] [dosya adı]
// Ctrl+C duraklatır; aynı komutu (dosya adıyla) tekrar çalıştırınca kaldığı yerden devam eder.
if (args.Length == 0)
{
    Console.WriteLine("Kullanım: Indirici.Cli <url> [klasör] [bağlantı sayısı] [dosya adı]");
    return 1;
}

var url = args[0];
var folder = args.Length > 1 ? args[1] : Environment.CurrentDirectory;
var segments = args.Length > 2 && int.TryParse(args[2], out var n) ? n : 8;
var fileName = args.Length > 3 ? args[3] : null;

using var http = HttpProbe.CreateHttpClient();
var task = new HttpDownloadTask(http, url, folder, segments, fileName: fileName);

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Console.WriteLine("\nDuraklatılıyor…");
    _ = task.PauseAsync();
};

var started = DateTime.Now;
task.Start();
while (true)
{
    await Task.Delay(500);
    var pct = task.TotalSize > 0 ? task.Downloaded * 100.0 / task.TotalSize : 0;
    Console.Write($"\r{task.DisplayName}  {pct,5:0.0}%  {Format.Bytes(task.Downloaded)}/{Format.Bytes(task.TotalSize)}  " +
                  $"{Format.Speed(task.Speed),-12} bağlantı:{task.ActiveConnections,-3} {Format.Status(task),-14}");
    if (task.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Paused && !task.IsRunning)
        break;
}

Console.WriteLine();
Console.WriteLine($"Sonuç: {Format.Status(task)}  ({(DateTime.Now - started).TotalSeconds:0.0} sn)");
if (task.Status == DownloadStatus.Completed) Console.WriteLine($"Dosya: {task.FilePath}");
if (task.LastException is not null && Environment.GetEnvironmentVariable("INDIRICI_DEBUG") == "1")
    Console.WriteLine(task.LastException);
return task.Status == DownloadStatus.Completed ? 0 : 2;
