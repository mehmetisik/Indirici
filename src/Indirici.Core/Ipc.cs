using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace Indirici.Core;

/// <summary>
/// Masaüstü uygulaması ile yardımcı süreçler (tarayıcı köprüsü, ikinci açılan kopya) arasındaki iletişim.
/// Adlandırılmış kanal (named pipe) yalnızca aynı Windows kullanıcısına açıktır (CurrentUserOnly).
/// Her bağlantıda bir satır JSON istek, bir satır JSON yanıt.
/// </summary>
public static class Ipc
{
    public const string Version = "1.0";

    public static string PipeName => "Indirici-" + Environment.UserName;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>İsteği uygulamaya gönderir. Uygulama çalışmıyorsa null döner.</summary>
    public static async Task<JsonObject?> SendAsync(JsonObject request, int connectTimeoutMs, CancellationToken ct = default)
    {
        using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await client.ConnectAsync(connectTimeoutMs, ct);
        }
        catch (TimeoutException)
        {
            return null;
        }

        await WriteLineAsync(client, request, ct);
        return await ReadLineAsync(client, ct);
    }

    public static async Task WriteLineAsync(Stream stream, JsonObject message, CancellationToken ct)
    {
        var bytes = Utf8.GetBytes(message.ToJsonString() + "\n");
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    public static async Task<JsonObject?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Utf8, false, 4096, leaveOpen: true);
        var line = await reader.ReadLineAsync(ct);
        return line is null ? null : JsonNode.Parse(line) as JsonObject;
    }

    public static JsonObject Error(string message) => new() { ["ok"] = false, ["error"] = message };
}
