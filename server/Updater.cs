using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClassroomServer;

/// <summary>
/// Atualização automática do servidor a partir das Releases do GitHub.
/// De X em X minutos vê a release "auto" do repositório; se o ClassroomServer.exe publicado for diferente
/// do que está a correr, descarrega-o e agenda uma troca (parar serviço → copiar → arrancar) com o Agendador
/// de Tarefas do Windows, para que a troca sobreviva ao fim deste processo.
///
/// NOTA: em Windows Server 2008 R2 a ligação de saída ao GitHub precisa de TLS 1.2 no SChannel; se não estiver
/// ligado, a verificação falha (fica registado) e a atualização continua a poder ser feita à mão.
/// </summary>
public sealed class Updater : BackgroundService
{
    private readonly ServerConfig _cfg;
    private readonly ILogger<Updater> _log;
    private readonly IServiceProvider? _sp;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>Para a consola: quando foi a última verificação e o que deu.</summary>
    public static DateTimeOffset? LastCheck { get; private set; }
    public static string LastResult { get; private set; } = "Ainda não verificou.";
    public static bool LastOk { get; private set; }

    public async Task<string> CheckAndRecord(bool force)
    {
        try
        {
            var msg = await CheckOnce(default, force);
            LastOk = true;
            LastResult = msg;
            return msg;
        }
        catch (Exception ex)
        {
            LastOk = false;
            LastResult = "Falhou a ligação ao GitHub: " + ex.Message +
                         (ex.InnerException != null ? " (" + ex.InnerException.Message + ")" : "");
            return LastResult;
        }
        finally { LastCheck = DateTimeOffset.Now; }
    }

    public Updater(ServerConfig cfg, ILogger<Updater> log, IServiceProvider? sp = null)
    {
        _cfg = cfg;
        _log = log;
        _sp = sp;
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("SalaViva-Updater");
    }

    private string StateFile => Path.Combine(ServerConfig.DataDir, "update", "estado.json");

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), ct).ContinueWith(_ => { });
        while (!ct.IsCancellationRequested)
        {
            if (!_cfg.AutoUpdate) { await Task.Delay(TimeSpan.FromMinutes(5), ct).ContinueWith(_ => { }); continue; }
            var msg = await CheckAndRecord(force: false);
            _log.LogInformation("Auto-update: {Msg}", msg);
            await Task.Delay(TimeSpan.FromMinutes(Math.Clamp(_cfg.UpdateCheckMinutes, 10, 1440)), ct)
                .ContinueWith(_ => { });
        }
    }

    /// <summary>Dentro da janela de manutenção (ex.: "20:00-07:00", pode atravessar a meia-noite)?</summary>
    private bool InWindow()
    {
        var parts = (_cfg.UpdateWindow ?? "").Split('-');
        if (parts.Length != 2 || !TimeSpan.TryParse(parts[0], out var a) || !TimeSpan.TryParse(parts[1], out var b)) return true;
        var now = DateTime.Now.TimeOfDay;
        return a <= b ? now >= a && now < b : now >= a || now < b;
    }

    private bool TeachersOnline() => (_sp?.GetService(typeof(Hub)) as Hub)?.TeacherCount > 0;

    public async Task<string> CheckOnce(CancellationToken ct = default, bool force = true)
    {
        var api = _cfg.UpdateReleaseApi;
        using var resp = await Http.GetAsync(api, ct);
        resp.EnsureSuccessStatusCode();
        var release = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))!;
        var assets = release["assets"]?.AsArray() ?? new JsonArray();
        var asset = assets.FirstOrDefault(a =>
            string.Equals((string?)a?["name"], _cfg.UpdateAssetName, StringComparison.OrdinalIgnoreCase));
        if (asset == null) return $"A release não tem o ficheiro {_cfg.UpdateAssetName}.";

        var url = (string)asset!["browser_download_url"]!;
        var size = (long?)asset["size"] ?? 0;
        var updatedAt = (string?)asset["updated_at"] ?? "";

        // 1) agente dos PCs: renova a partilha de instalação (os PCs atualizam-se sozinhos ao ver a diferença)
        var agentMsg = "";
        var agentAsset = assets.FirstOrDefault(a => string.Equals((string?)a?["name"], "SalaViva-Agente.zip", StringComparison.OrdinalIgnoreCase));
        if (agentAsset != null && (force || (InWindow() && !TeachersOnline())))
            agentMsg = await RefreshAgentShare((string)agentAsset["browser_download_url"]!, (string?)agentAsset["updated_at"] ?? "", ct, (string?)agentAsset["digest"]);

        // 2) o próprio servidor
        var state = ReadState();
        var runningSha = Sha256(Environment.ProcessPath!);
        // só está "em dia" se a release é a mesma E o programa a correr é mesmo o dessa release
        // (se uma troca anterior falhou, volta a tentar)
        if (state.Size == size && state.UpdatedAt == updatedAt && state.ExeSha == runningSha)
            return "Já está na versão mais recente." + agentMsg;
        if (!force && File.Exists(FailedFile) && state.Size == size && state.UpdatedAt == updatedAt)
            return "A última versão não arrancou e foi reposta a anterior. À espera de uma versão corrigida." + agentMsg;
        if (!force && (!InWindow() || TeachersOnline()))
            return $"Há versão nova; fica para a janela de manutenção ({_cfg.UpdateWindow}) sem consolas abertas.";

        var upd = Path.GetDirectoryName(StateFile)!;
        Directory.CreateDirectory(upd);
        var zip = Path.Combine(upd, "novo.zip");
        await Download(url, zip, ct, (string?)asset["digest"]);

        // o ZIP traz o ClassroomServer.exe e a pasta wwwroot (a consola web)
        var newDir = Path.Combine(upd, "novo");
        if (Directory.Exists(newDir)) Directory.Delete(newDir, true);
        ZipFile.ExtractToDirectory(zip, newDir);
        File.Delete(zip);
        var newExe = Directory.GetFiles(newDir, "ClassroomServer.exe", SearchOption.AllDirectories).FirstOrDefault();
        if (newExe == null) return "O ZIP não tem o ClassroomServer.exe.";

        var running = Environment.ProcessPath!;
        var webNew = Path.Combine(Path.GetDirectoryName(newExe)!, "wwwroot");
        var webNow = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var newSha = Sha256(newExe);
        WriteState(size, updatedAt, newSha);
        if (newSha == Sha256(running) && SameDir(webNew, webNow))
            return "A versão publicada é igual à atual. Nada a trocar.";
        if (OperatingSystem.IsWindows())
        {
            ScheduleSwap(Path.GetDirectoryName(newExe)!, Path.GetDirectoryName(running)!);
            _log.LogWarning("Auto-update: nova versão descarregada; troca agendada em ~1 minuto.");
            return "Nova versão descarregada. O serviço vai reiniciar dentro de ~1 minuto." + agentMsg;
        }
        return "Nova versão descarregada em " + newDir + " (troca automática só em Windows).";
    }

    /// <summary>Atualiza C:\Deploy\SalaDeAula\leve (e o instalar-agora.ps1) com o agente da release.</summary>
    private async Task<string> RefreshAgentShare(string url, string updatedAt, CancellationToken ct, string? digest)
    {
        var deploy = _cfg.DeployDir;
        var leve = Path.Combine(deploy, "leve");
        if (!Directory.Exists(leve)) return " (partilha do agente não encontrada)";
        var marker = Path.Combine(Path.GetDirectoryName(StateFile)!, "agente-release.txt");
        if (File.Exists(marker) && File.ReadAllText(marker).Trim() == updatedAt) return "";

        var dir = Path.Combine(Path.GetDirectoryName(StateFile)!, "agente");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var zip = Path.Combine(dir, "agente.zip");
        await Download(url, zip, ct, digest);
        ZipFile.ExtractToDirectory(zip, Path.Combine(dir, "x"));
        var newLeve = Directory.GetDirectories(Path.Combine(dir, "x"), "leve", SearchOption.AllDirectories).FirstOrDefault();
        if (newLeve == null) return " (o ZIP do agente não tem a pasta leve)";
        var failed = 0;
        foreach (var f in Directory.GetFiles(newLeve))
        {
            try { File.Copy(f, Path.Combine(leve, Path.GetFileName(f)), true); }
            catch { failed++; } // ficheiro em uso (um PC a instalar nesse momento): fica para a próxima
        }
        var ps = Directory.GetFiles(Path.Combine(dir, "x"), "instalar-agora.ps1", SearchOption.AllDirectories).FirstOrDefault();
        if (ps != null) try { File.Copy(ps, Path.Combine(deploy, "instalar-agora.ps1"), true); } catch { }
        if (failed == 0) File.WriteAllText(marker, updatedAt);
        try { Directory.Delete(dir, true); } catch { }
        AgentShareChanged?.Invoke();
        return failed == 0 ? " Agente dos PCs atualizado na partilha." : " Agente: alguns ficheiros estavam em uso; tenta de novo na próxima verificação.";
    }

    /// <summary>Avisa o hub para mandar os PCs ligados atualizarem-se.</summary>
    public static event Action? AgentShareChanged;

    /// <summary>Descarrega e confirma o ficheiro com o SHA-256 publicado pelo GitHub ("sha256:…").</summary>
    private async Task Download(string url, string dest, CancellationToken ct, string? digest)
    {
        using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(dest);
            await resp.Content.CopyToAsync(fs, ct);
        }
        if (digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true &&
            !Sha256(dest).Equals(digest[7..], StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(dest);
            throw new IOException("o ficheiro descarregado veio corrompido; tenta de novo");
        }
    }

    private static bool SameDir(string a, string b)
    {
        if (!Directory.Exists(a) || !Directory.Exists(b)) return false;
        var fa = Directory.GetFiles(a).Select(Path.GetFileName).OrderBy(x => x).ToList();
        var fb = Directory.GetFiles(b).Select(Path.GetFileName).OrderBy(x => x).ToList();
        if (!fa.SequenceEqual(fb)) return false;
        return fa.All(f => Sha256(Path.Combine(a, f!)) == Sha256(Path.Combine(b, f!)));
    }

    private static string StartedFile => Path.Combine(ServerConfig.DataDir, "update", "arrancou.txt");
    private static string FailedFile => Path.Combine(ServerConfig.DataDir, "update", "falhou.txt");

    /// <summary>Chamado quando o servidor já aceita ligações: diz ao script de troca que a versão nova arrancou.</summary>
    public static void MarkStarted()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StartedFile)!);
            File.WriteAllText(StartedFile, AppVersion.Version);
        }
        catch { }
    }

    /// <summary>
    /// Script que troca o programa: guarda a versão atual, instala a nova e espera até 90 s que ela arranque.
    /// Se não arrancar, repõe a anterior — uma versão com defeito nunca deixa a escola sem consola de manhã.
    /// </summary>
    public static string SwapScript(string newDir, string targetDir, string updateDir)
    {
        var old = Path.Combine(updateDir, "anterior");
        string Q(params string[] p) => "\"" + Path.Combine(p) + "\"";
        return string.Join("\r\n", new[]
        {
            "@echo off",
            // net stop pode ficar pendurado: em segundo plano, com limite, e depois mata o processo
            "start \"\" /b net stop ClassroomServer",
            "ping -n 21 127.0.0.1 > nul",
            "call :matar",
            $"if exist {Q(old)} rmdir /s /q {Q(old)}",
            $"mkdir {Q(old)}",
            $"copy /y {Q(targetDir, "ClassroomServer.exe")} {Q(old, "ClassroomServer.exe")}",
            $"xcopy /e /y /i {Q(targetDir, "wwwroot")} {Q(old, "wwwroot")}",
            $"del /q {Q(updateDir, "arrancou.txt")} {Q(updateDir, "falhou.txt")} 2> nul",
            $"set ORIGEM={newDir}",
            "call :instalar",
            "if errorlevel 1 goto repor",
            "net start ClassroomServer",
            "set n=0",
            ":esperar",
            $"if exist {Q(updateDir, "arrancou.txt")} goto fim",
            "set /a n+=1",
            "if %n% geq 18 goto repor",
            "ping -n 6 127.0.0.1 > nul",
            "goto esperar",
            ":repor",
            $"echo falhou> {Q(updateDir, "falhou.txt")}",
            "start \"\" /b net stop ClassroomServer",
            "ping -n 6 127.0.0.1 > nul",
            $"set ORIGEM={old}",
            "call :instalar",
            "net start ClassroomServer",
            ":fim",
            "schtasks /delete /tn SalaVivaUpdate /f",
            "exit /b 0",
            "",
            ":matar",
            "taskkill /f /im ClassroomServer.exe > nul 2>&1",
            "ping -n 4 127.0.0.1 > nul",
            "exit /b 0",
            "",
            ":instalar",
            "set n=0",
            ":copiar",
            "call :matar",
            $"copy /y \"%ORIGEM%\\ClassroomServer.exe\" {Q(targetDir, "ClassroomServer.exe")} && goto copiado",
            "set /a n+=1",
            "if %n% geq 10 exit /b 1",
            "goto copiar",
            ":copiado",
            $"xcopy /e /y /i \"%ORIGEM%\\wwwroot\" {Q(targetDir, "wwwroot")}",
            "exit /b 0",
            "",
        });
    }

    /// <summary>Agenda uma tarefa única (SYSTEM) que para o serviço, troca o exe e a consola web, e volta a arrancar.</summary>
    private void ScheduleSwap(string newDir, string targetDir)
    {
        var dir = Path.GetDirectoryName(StateFile)!;
        var cmd = Path.Combine(dir, "trocar.cmd");
        File.WriteAllText(cmd, SwapScript(newDir, targetDir, dir));
        // corre daqui a 1 minuto, como SYSTEM, independente deste processo
        var when = DateTime.Now.AddMinutes(1).ToString("HH:mm");
        Run("schtasks.exe", $"/create /tn SalaVivaUpdate /ru SYSTEM /sc once /st {when} /tr \"cmd /c \\\"{cmd}\\\"\" /f");
    }

    private static void Run(string exe, string args)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args)
        { UseShellExecute = false, CreateNoWindow = true });
        p?.WaitForExit(15000);
    }

    private static string Sha256(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(s));
    }

    private sealed record UpdateState(long Size, string UpdatedAt, string? ExeSha = null);

    private UpdateState ReadState()
    {
        try { return JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(StateFile)) ?? new(0, ""); }
        catch { return new(0, "", null); }
    }

    private void WriteState(long size, string updatedAt, string exeSha)
    {
        try { File.WriteAllText(StateFile, JsonSerializer.Serialize(new UpdateState(size, updatedAt, exeSha))); }
        catch { }
    }
}
