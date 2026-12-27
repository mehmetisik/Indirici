using System.Net.Http.Headers;
using System.Net.Sockets;

namespace Indirici.Core;

/// <summary>İnternet kesintisini öbür hatalardan ayırır (bkz. DownloadManager: bağlantı gelince kendiliğinden sürdürme).</summary>
internal static class Connection
{
    /// <summary>Hata, sunucudan yanıt alınamadığı için mi oldu? (404 gibi bir yanıt geldiyse bağlantı vardır.)</summary>
    public static bool IsLost(Exception ex) => ex switch
    {
        HttpRequestException h => h.StatusCode is null && h.HttpRequestError != HttpRequestError.SecureConnectionError,
        HttpIOException or SocketException or TimeoutException or OperationCanceledException => true,
        IOException { InnerException: SocketException } => true,
        _ => false,
    };

    /// <summary>yt-dlp'nin hata satırı bir bağlantı sorununu mu anlatıyor?</summary>
    public static bool IsLost(string? error)
    {
        if (string.IsNullOrEmpty(error)) return false;
        string[] signs =
        [
            "getaddrinfo failed", "Failed to resolve", "Temporary failure in name resolution", "Failed to establish a new connection",
            "timed out", "Connection reset", "Connection aborted", "Connection refused", "Network is unreachable", "No route to host",
            "Remote end closed connection", "WinError 10051", "WinError 10053", "WinError 10054", "WinError 10060", "WinError 10061", "WinError 10065",
        ];
        return signs.Any(s => error.Contains(s, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Windows'un kendi bilgisi; ağa hiçbir şey gönderilmez. Öğrenilemezse "var" sayılır.</summary>
    public static bool WindowsSaysOnline()
    {
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            // INetworkListManager
            var type = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"))!;
            dynamic list = Activator.CreateInstance(type)!;
            return (bool)list.IsConnectedToInternet;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>İndirmenin kendi sunucusu yanıt veriyor mu? Başka hiçbir adrese gidilmez; çerez gönderilmez.</summary>
    public static async Task<bool> CanReachAsync(HttpClient http, string origin)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var request = new HttpRequestMessage(HttpMethod.Get, origin);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return true; // 404 bile olsa sunucuya ulaşıldı
        }
        catch (Exception ex)
        {
            return !IsLost(ex); // örn. sertifika hatası: ulaşıldı, gerisini indirme motoru söylesin
        }
    }
}