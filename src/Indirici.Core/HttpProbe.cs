using System.Net;
using System.Net.Http.Headers;

namespace Indirici.Core;

public static class HttpProbe
{
    public static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            // Sıkıştırma kapalı olmalı: parça (Range) istekleri ham baytlara göre çalışır.
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 64,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            // Çerezler tarayıcıdan başlık olarak gelecek.
            UseCookies = false,
            ConnectCallback = HappyEyeballs.ConnectAsync,
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        // Dürüst bir kimlik: sahte "Chrome" kimliği gönderen istemcileri birçok sunucu bot sayıp engelliyor.
        // Tarayıcı eklentisinden gelen indirmelerde tarayıcının gerçek başlıkları (User-Agent, Cookie, Referer)
        // birlikte gönderilir ve bunun yerine geçer.
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Indirici/1.0");
        return http;
    }

    public static void ApplyHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string> headers)
    {
        foreach (var (key, value) in headers)
        {
            // "x-indirici-…" iç kullanım içindir (örn. çerez dosyası), sunucuya gönderilmez.
            if (key.StartsWith("x-indirici-", StringComparison.OrdinalIgnoreCase)) continue;
            request.Headers.TryAddWithoutValidation(key, value);
        }
    }

    /// <summary>Dosyanın boyutunu, adını ve parçalı indirmeyi destekleyip desteklemediğini öğrenir.</summary>
    public static async Task<ProbeResult> ProbeAsync(
        HttpClient http, string url, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        // HEAD yerine "bytes=0-0" ile GET: birçok sunucu HEAD'i yanlış yanıtlıyor.
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyHeaders(request, headers);
        request.Headers.Range = new RangeHeaderValue(0, 0);

        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            response.Dispose();
            using var plain = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyHeaders(plain, headers);
            response = await http.SendAsync(plain, HttpCompletionOption.ResponseHeadersRead, ct);
        }

        using (response)
        {
            response.EnsureSuccessStatusCode();

            long total;
            bool supportsRange;
            var contentRange = response.Content.Headers.ContentRange;
            if (response.StatusCode == HttpStatusCode.PartialContent && contentRange?.Length is long length)
            {
                total = length;
                supportsRange = true;
            }
            else
            {
                total = response.Content.Headers.ContentLength ?? -1;
                supportsRange = false;
            }

            var disposition = response.Content.Headers.ContentDisposition;
            var name = (disposition?.FileNameStar ?? disposition?.FileName)?.Trim('"');
            if (string.IsNullOrWhiteSpace(name))
                name = FileNameHelper.FromUrl(response.RequestMessage?.RequestUri?.ToString() ?? url);

            var contentType = response.Content.Headers.ContentType?.MediaType;
            name = FileNameHelper.EnsureExtension(FileNameHelper.Sanitize(name), contentType);

            return new ProbeResult(
                total,
                supportsRange,
                name,
                response.Headers.ETag?.Tag,
                response.Content.Headers.LastModified?.ToString("R"),
                contentType);
        }
    }
}
