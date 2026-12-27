using System.Net.Sockets;

namespace Indirici.Core;

/// <summary>
/// İşlemci dostu ağ akışı. Yavaş (ya da sunucunun bilerek yavaşlattığı) bağlantılarda veri tek tek küçük
/// paketlerle gelir. Şifreleme katmanı (TLS) her paket için ayrı uyanır: 40 MB için ~30 bin uyanma.
/// Uzun bir aktarımın ortasında soket tamponunda çok az veri varsa okumadan önce kısa bir süre beklenir;
/// paketler işletim sisteminin tamponunda birikir ve tek seferde alınır. Veri zaten hızlı geliyorsa
/// (tamponda yeterince veri varsa) hiç beklenmez, yani hız düşmez.
/// </summary>
internal sealed class PacedNetworkStream(Socket socket) : Stream
{
    /// <summary>Bu kadar veri okunmadan bekleme yapılmaz: el sıkışma ve başlıklar gecikmesin.</summary>
    private const long BulkThreshold = 512 * 1024;
    private const int EnoughAvailable = 16 * 1024;
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(10);

    private readonly NetworkStream _inner = new(socket, ownsSocket: true);
    private long _received;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        // TLS katmanı genelde bir kayıt (~16 KB) kadar ister; tamponda o kadar varsa beklemeye gerek yok.
        // Boş okuma (bağlantı canlı mı denetimi) hiç bekletilmez.
        if (_received >= BulkThreshold && buffer.Length > 0)
        {
            try
            {
                if (socket.Available < Math.Min(buffer.Length, EnoughAvailable)) await Task.Delay(Pause, ct);
            }
            catch (ObjectDisposedException)
            {
            }
        }
        int n = await _inner.ReadAsync(buffer, ct);
        _received += n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
    {
        int n = _inner.Read(buffer, offset, count);
        _received += n;
        return n;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        // Yeni istek gönderiliyor: yanıt başlıkları beklemeden okunsun.
        _received = 0;
        return _inner.WriteAsync(buffer, ct);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
    {
        _received = 0;
        _inner.Write(buffer, offset, count);
    }

    public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
    public override void Flush() => _inner.Flush();

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync() => _inner.DisposeAsync();
}
