using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Indirici.Core;

/// <summary>
/// Tarayıcı çerezlerini yt-dlp'nin okuduğu Netscape "cookies.txt" biçimine çevirir.
/// Metin indirmenin başlıkları arasında <see cref="HeaderKey"/> adıyla taşınır (diske DPAPI ile şifreli yazılır),
/// sunucuya başlık olarak hiç gönderilmez.
/// </summary>
public static class CookieFile
{
    public const string HeaderKey = "x-indirici-cookies";

    /// <param name="onlyDomain">Doluysa yalnız bu alan adının (ve alt alan adlarının) çerezleri alınır.</param>
    public static string? FromJson(JsonArray cookies, string? onlyDomain = null)
    {
        var sb = new StringBuilder("# Netscape HTTP Cookie File\n");
        int count = 0;
        foreach (var node in cookies)
        {
            if (node is not JsonObject c) continue;
            var domain = Str(c, "domain");
            var name = Str(c, "name");
            var value = Str(c, "value") ?? "";
            if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(name)) continue;
            if (onlyDomain is not null && !("." + domain.TrimStart('.')).EndsWith("." + onlyDomain, StringComparison.OrdinalIgnoreCase)) continue;
            // Sekme ve satır sonu biçimi bozar.
            if ((domain + name + value).AsSpan().IndexOfAny('\t', '\n', '\r') >= 0) continue;

            bool hostOnly = Bool(c, "hostOnly");
            if (hostOnly) domain = domain.TrimStart('.');
            else if (!domain.StartsWith('.')) domain = "." + domain;

            long expires = c["expirationDate"] is JsonValue e && e.TryGetValue<double>(out var d) ? (long)d : 0;
            var path = Str(c, "path") ?? "/";

            sb.Append(Bool(c, "httpOnly") ? "#HttpOnly_" : "")
              .Append(domain).Append('\t')
              .Append(hostOnly ? "FALSE" : "TRUE").Append('\t')
              .Append(path).Append('\t')
              .Append(Bool(c, "secure") ? "TRUE" : "FALSE").Append('\t')
              .Append(expires.ToString(CultureInfo.InvariantCulture)).Append('\t')
              .Append(name).Append('\t')
              .Append(value).Append('\n');
            count++;
        }
        return count > 0 ? sb.ToString() : null;
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool Bool(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
