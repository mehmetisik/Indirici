using System.Net;
using System.Net.Sockets;

namespace Indirici.Core;

/// <summary>
/// RFC 8305 "Happy Eyeballs": IPv6 ve IPv4 adreslerine kısa aralıklarla paralel bağlanmayı dener,
/// ilk başaranı kullanır. .NET varsayılan olarak adresleri sırayla dener; IPv6 yolu bozuk olan
/// ağlarda (çok yaygın) her bağlantı zaman aşımına kadar takılır. Tarayıcılar ve curl da böyle çalışır.
/// </summary>
internal static class HappyEyeballs
{
    private static readonly TimeSpan Stagger = TimeSpan.FromMilliseconds(250);

    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, ct);
        if (addresses.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);

        var ordered = Interleave(addresses);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new List<Task<Socket>>();
        Exception? lastError = null;
        int next = 0;

        try
        {
            while (next < ordered.Count || pending.Count > 0)
            {
                if (next < ordered.Count)
                    pending.Add(ConnectOneAsync(ordered[next++], port, cts.Token));

                Task wait = Task.WhenAny(pending);
                if (next < ordered.Count)
                    wait = Task.WhenAny(wait, Task.Delay(Stagger, cts.Token));
                await wait;

                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    var attempt = pending[i];
                    if (!attempt.IsCompleted) continue;
                    pending.RemoveAt(i);
                    if (attempt.IsCompletedSuccessfully)
                        return new PacedNetworkStream(attempt.Result);
                    lastError = attempt.Exception?.InnerException ?? lastError;
                }
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            cts.Cancel();
            // Kaybeden ama yine de bağlanan soketleri kapat.
            foreach (var p in pending)
                _ = p.ContinueWith(t => t.Result.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
        }

        throw lastError ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private static async Task<Socket> ConnectOneAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>IPv6, IPv4, IPv6, IPv4… sırası.</summary>
    private static List<IPAddress> Interleave(IPAddress[] addresses)
    {
        var v6 = new Queue<IPAddress>(addresses.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6));
        var v4 = new Queue<IPAddress>(addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork));
        var result = new List<IPAddress>(addresses.Length);
        while (v6.Count > 0 || v4.Count > 0)
        {
            if (v6.Count > 0) result.Add(v6.Dequeue());
            if (v4.Count > 0) result.Add(v4.Dequeue());
        }
        return result;
    }
}
