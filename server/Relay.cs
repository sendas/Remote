using System.IO.Pipes;

namespace ClassroomServer;

/// <summary>
/// Reencaminhador: "ClassroomServer.exe relay SERVIDOR". Corre num servidor a que todas as redes chegam
/// (ex.: um controlador de domínio, visível a partir da Wi-Fi minedu) e passa cada ligação de agente
/// recebida em \\ESTE\pipe\SalaDeAula para \\SERVIDOR\pipe\SalaDeAula, sem ler nem guardar nada.
/// Não abre portas novas (usa a 445 que já existe) e não tem consola nem dados.
/// </summary>
public static class Relay
{
    public static int Run(string target, string? listen = null)
    {
        if (!string.IsNullOrWhiteSpace(listen)) RelayService.ListenName = listen;
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddWindowsService(o => o.ServiceName = "SalaVivaRelay");
        builder.Services.AddHostedService(sp => new RelayService(target, sp.GetRequiredService<ILogger<RelayService>>()));
        builder.Build().Run();
        return 0;
    }
}

public sealed class RelayService : BackgroundService
{
    /// <summary>Nome do pipe onde o reencaminhador escuta (por omissão o mesmo do servidor).</summary>
    public static string ListenName = PipeListener.PipeName;
    private readonly string _target;
    private readonly ILogger<RelayService> _log;

    public RelayService(string target, ILogger<RelayService> log)
    {
        _target = target;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // (texto montado antes: um modelo de registo com nomes repetidos fazia o serviço ir abaixo)
        try { _log.LogInformation("{Msg}", $@"Reencaminhador: \\{Environment.MachineName}\pipe\{PipeListener.PipeName} -> \\{_target}\pipe\{PipeListener.PipeName}"); } catch { }
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try { server = PipeListener.Create(ListenName); }
            catch (Exception ex) { _log.LogError("Não consegui criar o pipe: {Msg}", ex.Message); await Task.Delay(5000, ct); continue; }
            try { await server.WaitForConnectionAsync(ct); }
            catch { server.Dispose(); if (ct.IsCancellationRequested) break; continue; }
            _ = Forward(server, ct);
        }
    }

    private async Task Forward(NamedPipeServerStream from, CancellationToken ct)
    {
        using var a = from;
        try
        {
            using var b = new NamedPipeClientStream(_target, PipeListener.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await b.ConnectAsync(10000, ct);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // em pedaços de 32 KB: os pipes pela rede não aceitam escritas grandes
            var up = Pump(a, b, stop.Token);
            var down = Pump(b, a, stop.Token);
            await Task.WhenAny(up, down);
            stop.Cancel();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Ligação reencaminhada falhou: {Msg}", ex.Message);
        }
        catch { }
    }

    private static async Task Pump(Stream src, Stream dst, CancellationToken ct)
    {
        var buf = new byte[32 * 1024];
        try
        {
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                await dst.FlushAsync(ct);
            }
        }
        catch { }
    }
}
