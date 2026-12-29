using System.Diagnostics;
using System.IO.Compression;

namespace ClassroomServer;

/// <summary>
/// Cópia diária do que não se consegue recriar: utilizadores, salas, chave dos agentes e certificado. Fica fora da pasta
/// do programa (C:\ProgramData\SalaViva\copias), para sobreviver se essa pasta for apagada, e só os administradores a
/// podem abrir, porque contém a chave. Está no mesmo disco: não substitui a cópia de segurança do servidor.
/// </summary>
public sealed class ConfigBackup : BackgroundService
{
    public const int Keep = 30;
    private static readonly string[] Files = { "classroom-server.json", "server.pfx", "vistos.json" };
    private readonly ILogger<ConfigBackup> _log;
    public ConfigBackup(ILogger<ConfigBackup> log) => _log = log;

    public static string Dir => Environment.GetEnvironmentVariable("CLASSROOM_BACKUP") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SalaViva", "copias");
    public static string Error { get; private set; } = "";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), ct).ContinueWith(_ => { });
        while (!ct.IsCancellationRequested)
        {
            try { if (Run(DateTime.Now)) _log.LogInformation("Cópia de segurança feita em {Dir}", Dir); Error = ""; }
            catch (Exception ex) { Error = ex.Message; _log.LogWarning("Cópia de segurança: {Msg}", ex.Message); }
            await Task.Delay(TimeSpan.FromHours(1), ct).ContinueWith(_ => { });
        }
    }

    private static FileInfo[] All()
    {
        var d = new DirectoryInfo(Dir);
        return d.Exists ? d.GetFiles("salaviva-*.zip").OrderByDescending(f => f.Name).ToArray() : Array.Empty<FileInfo>();
    }

    public static object Status()
    {
        try
        {
            var all = All();
            return new { dir = Dir, count = all.Length, last = all.FirstOrDefault()?.LastWriteTime, error = Error };
        }
        catch (Exception ex) { return new { dir = Dir, count = 0, last = (DateTime?)null, error = ex.Message }; }
    }

    /// <summary>Faz a cópia de hoje, se ainda não existir, e apaga as mais antigas. true se fez uma cópia.</summary>
    public static bool Run(DateTime now)
    {
        var dest = Path.Combine(Dir, $"salaviva-{now:yyyy-MM-dd}.zip");
        if (File.Exists(dest)) return false;
        Directory.CreateDirectory(Dir);
        Protect(Dir); // antes de escrever: o ficheiro já nasce fechado
        var tmp = dest + ".tmp";
        File.Delete(tmp);
        using (var z = ZipFile.Open(tmp, ZipArchiveMode.Create))
            foreach (var f in Files)
            {
                var p = Path.Combine(ServerConfig.DataDir, f);
                if (!File.Exists(p)) continue;
                using var from = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var to = z.CreateEntry(f).Open();
                from.CopyTo(to);
            }
        File.Move(tmp, dest);
        foreach (var old in All().Skip(Keep)) old.Delete();
        return true;
    }

    private static void Protect(string dir)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return;
        }
        using var p = Process.Start(new ProcessStartInfo("icacls.exe", $"\"{dir}\" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F")
        { UseShellExecute = false, CreateNoWindow = true })!;
        if (!p.WaitForExit(15000) || p.ExitCode != 0) throw new IOException("não consegui proteger a pasta " + dir);
    }
}
