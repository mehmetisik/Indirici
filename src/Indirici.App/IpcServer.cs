using System.IO.Pipes;
using System.Text.Json.Nodes;
using Indirici.Core;

namespace Indirici.App;

/// <summary>Tarayıcı köprüsünün ve ikinci kopyanın bağlandığı adlandırılmış kanal sunucusu.</summary>
public static class IpcServer
{
    public static void Start(Func<JsonObject, Task<JsonObject>> handler, CancellationToken ct)
    {
        _ = Task.Run(() => LoopAsync(handler, ct), ct);
    }

    private static async Task LoopAsync(Func<JsonObject, Task<JsonObject>> handler, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(Ipc.PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                await Task.Delay(500, ct);
                continue;
            }
            _ = HandleAsync(server, handler);
        }
    }

    private static async Task HandleAsync(NamedPipeServerStream server, Func<JsonObject, Task<JsonObject>> handler)
    {
        using (server)
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            try
            {
                var request = await Ipc.ReadLineAsync(server, timeout.Token);
                if (request is null) return;
                JsonObject response;
                try
                {
                    response = await handler(request);
                }
                catch (Exception ex)
                {
                    response = Ipc.Error(ex.Message);
                }
                await Ipc.WriteLineAsync(server, response, timeout.Token);
            }
            catch
            {
                // Bozuk ya da yarım istek: yok say.
            }
        }
    }
}
