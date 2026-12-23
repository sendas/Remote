using System.Diagnostics;
using System.Drawing;
using System.Text.Json.Nodes;

namespace ClassroomAgent;

/// <summary>Aplicação que corre na sessão do aluno: ícone na barra, bloqueio, partilha, mensagens.</summary>
internal sealed class AgentApp : ApplicationContext
{
    private readonly AgentConfig _cfg;
    private readonly AgentClient _client;
    private readonly Control _ui;          // para passar trabalho para a thread da interface
    private readonly NotifyIcon _tray;
    private readonly KeyboardBlocker _keys = new();
    private readonly System.Windows.Forms.Timer _timer;
    private readonly uint _session = Native.CurrentSessionId();

    private List<LockForm>? _lock;
    private string? _lockText;
    private List<BroadcastForm>? _broadcast;
    private ViewIndicator? _indicator;
    private ChatForm? _chat;
    private readonly List<PollForm> _polls = new();
    private bool _noInternet;
    private readonly List<NoticeForm> _notices = new();
    private DateTime? _disconnectedSince;
    private string _user = "";
    private int _tick;

    private byte[]? _pendingFrame;
    private int _frameScheduled;

    public AgentApp(AgentConfig cfg)
    {
        _cfg = cfg;
        _ui = new Control();
        _ui.CreateControl();
        _ = _ui.Handle;

        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("💬 Mensagens ao professor", null, (_, _) => Chat().Pop());
        trayMenu.Items.Add("📥 Pasta para entregar trabalhos", null, (_, _) => Classroom.OpenFolder(Classroom.HandInDir, _session));
        trayMenu.Items.Add("📁 Ficheiros recebidos do professor", null, (_, _) => Classroom.OpenFolder(Classroom.ReceivedDir, _session));
        _tray = new NotifyIcon
        {
            Icon = AppIcon.Get(),
            Text = "SalaViva — podes falar com o professor",
            Visible = cfg.ShowTrayIcon,
            ContextMenuStrip = trayMenu,
        };
        _tray.DoubleClick += (_, _) => Chat().Pop();

        _user = CurrentUser();
        _client = new AgentClient(cfg, () => _user);
        _client.Command += n => _ui.BeginInvoke((Action)(() => OnCommand(n)));
        _client.ShareFrame += OnShareFrame;
        _client.FileChunk += Classroom.FileChunk;
        _client.PackageReceived += OnPackage;
        Classroom.EnsureFolders(fixAcl: true);
        if (Program.RunningAsSystem) Classroom.SetInternet(true); // nunca fica sem Internet "esquecida" de uma sessão anterior
        _client.ConnectionChanged += up => _ui.BeginInvoke((Action)(() =>
        {
            _disconnectedSince = up ? null : DateTime.UtcNow;
            _tray.Text = up ? "SalaViva — ligado ao professor" : "SalaViva — sem ligação ao servidor";
            if (!up) { SetIndicator(false); Classroom.AbortIncoming(); }
        }));
        _client.Start();

        _timer = new System.Windows.Forms.Timer { Interval = 500 };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
        Log.Write($"Agente de sessão iniciado (sessão {_session}, SYSTEM={Program.RunningAsSystem}, sala '{cfg.Room}')");
    }

    private string CurrentUser() =>
        Program.RunningAsSystem ? Native.SessionUser(_session) : Environment.UserDomainName + "\\" + Environment.UserName;

    private void OnTick()
    {
        _tick++;

        // mantém avisos não-fecháveis por cima de tudo
        foreach (var nf in _notices) nf.Reassert();

        // mantém o bloqueio e a partilha por cima de tudo (e reativa após Ctrl+Alt+Del)
        if (_lock != null)
        {
            if (_lockUntil is { } until)
            {
                var left = until - DateTime.Now;
                if (left <= TimeSpan.Zero) { Unlock(); _client.Post(new { type = "unlocked" }); }
                else foreach (var f in _lock) f.SetCountdown(left);
            }
            if (_lock != null)
            {
                foreach (var f in _lock) f.Reassert();
                if (Program.RunningAsSystem) Native.BlockInput(true);
            }
        }
        else if (_broadcast != null)
        {
            foreach (var f in _broadcast) f.Reassert();
        }

        // failsafe: se o servidor desaparecer, não deixa a turma bloqueada para sempre
        if (_disconnectedSince is { } since && (_lock != null || _broadcast != null || _noInternet) &&
            DateTime.UtcNow - since > TimeSpan.FromMinutes(_client.FailsafeUnlockMinutes))
        {
            Log.Write("Failsafe: sem servidor há demasiado tempo, a desbloquear");
            Unlock();
            StopBroadcast();
            if (_noInternet) SetInternet(true);
        }

        // muda o utilizador (login/logout) -> avisa o servidor (a cada segundo: num PC partilhado, o ecrã
        // de um professor tem de desaparecer logo da consola)
        if (_tick % 2 == 0)
        {
            var u = CurrentUser();
            if (u != _user)
            {
                _user = u;
                _client.Post(new { type = "status", user = u });
            }
        }
    }

    private void OnCommand(JsonNode n)
    {
        try
        {
            switch (n["type"]?.GetValue<string>())
            {
                case "lock": Lock(n["text"]?.GetValue<string>(), ParseColor(n["color"]?.GetValue<string>()), n["seconds"]?.GetValue<int>() ?? 0); break;
                case "unlock": Unlock(); break;
                case "message": ShowMessage(n); break;
                case "chat": ReceiveChat(n); break;
                case "notice": ShowNotice(n); break;
                case "noticeOff": ClearNotices(); break;
                case "configure": Configure(n); break;
                case "minimize": MinimizeAll(); break;
                case "internet": SetInternet(n["on"]?.GetValue<bool>() ?? true); break;
                case "closeAll": Classroom.CloseAll(_session); break;
                case "selfUpdate": SelfUpdate(n["path"]?.GetValue<string>() ?? "", n["direct"]?.GetValue<bool>() ?? false); break;
                case "fileReceived": FileReceived(n["path"]?.GetValue<string>() ?? ""); break;
                case "collect": _ = Classroom.Collect(_client, n["batch"]?.GetValue<string>() ?? "entrega"); break;
                case "poll": ShowPoll(n); break;
                case "pollClose": ClosePoll(n["id"]?.GetValue<string>() ?? ""); break;
                case "mute": SetMute(n["on"]?.GetValue<bool>() ?? true); break;
                case "openUrl": OpenUrl(n["url"]?.GetValue<string>() ?? ""); break;
                case "broadcastStart": StartBroadcast(n["from"]?.GetValue<string>() ?? "professor"); break;
                case "broadcastStop": StopBroadcast(); break;
                case "stream": SetIndicator(n["on"]?.GetValue<bool>() ?? false); break;
                case "input": if (_lock == null) InputInjector.Handle(n); break;
                case "logoff": Logoff(); break;
                case "procs": SendProcesses(); break;
                case "kill": KillProcess(n["pid"]?.GetValue<int>() ?? 0); break;
                case "type": if (_lock == null) InputInjector.TypeText(n["text"]?.GetValue<string>() ?? ""); break;
                case "reboot": Run("shutdown.exe", "/r /t 10 /c \"O professor vai reiniciar este computador.\""); break;
                case "shutdown": Run("shutdown.exe", "/s /t 10 /c \"O professor vai desligar este computador.\""); break;
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Comando {n["type"]}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------ bloqueio
    private Color? _lockColor;
    private DateTime? _lockUntil;
    private void Lock(string? text, Color? color, int seconds = 0)
    {
        _lockText = text;
        _lockColor = color;
        _lockUntil = seconds > 0 ? DateTime.Now.AddSeconds(seconds) : null;
        if (_lock != null)
        {
            foreach (var f in _lock) f.SetText(text);
            return;
        }
        _lock = Screen.AllScreens.Select(s => new LockForm(s, text, color)).ToList();
        foreach (var f in _lock) f.Show();
        _keys.Enable();
        if (Program.RunningAsSystem) Native.BlockInput(true);
        Log.Write("Bloqueado");
    }

    private void Unlock()
    {
        if (_lock == null) return;
        if (Program.RunningAsSystem) Native.BlockInput(false);
        foreach (var f in _lock) { f.AllowClose = true; f.Close(); f.Dispose(); }
        _lock = null;
        _lockUntil = null;
        if (_broadcast == null) _keys.Disable();
        Log.Write("Desbloqueado");
    }

    // ------------------------------------------------------------ partilha do ecrã do professor
    private void StartBroadcast(string from)
    {
        StopBroadcast();
        _broadcast = Screen.AllScreens.Select(s => new BroadcastForm(s, from)).ToList();
        foreach (var f in _broadcast) f.Show();
        _lock?.ForEach(f => f.Reassert()); // se estiver bloqueado, o bloqueio continua por cima
        _keys.Enable();
    }

    private void StopBroadcast()
    {
        if (_broadcast == null) return;
        foreach (var f in _broadcast) { f.AllowClose = true; f.Close(); f.Dispose(); }
        _broadcast = null;
        if (_lock == null) _keys.Disable();
    }

    private void OnShareFrame(byte[] jpeg)
    {
        // corre na thread de rede: guarda só a imagem mais recente e agenda um único desenho
        Volatile.Write(ref _pendingFrame, jpeg);
        if (Interlocked.Exchange(ref _frameScheduled, 1) == 1) return;
        _ui.BeginInvoke((Action)(() =>
        {
            Interlocked.Exchange(ref _frameScheduled, 0);
            var data = Interlocked.Exchange(ref _pendingFrame, null);
            if (data == null || _broadcast == null) return;
            try
            {
                using var ms = new MemoryStream(data);
                using var img = Image.FromStream(ms);
                foreach (var f in _broadcast) f.ShowFrame(new Bitmap(img));
            }
            catch { /* frame corrompido: ignora */ }
        }));
    }

    // ------------------------------------------------------------ mensagens
    private void ShowMessage(JsonNode n)
    {
        var id = n["id"]?.GetValue<string>() ?? "";
        var form = new MessageForm(
            n["from"]?.GetValue<string>() ?? "Professor",
            n["title"]?.GetValue<string>() ?? "",
            n["text"]?.GetValue<string>() ?? "",
            n["allowReply"]?.GetValue<bool>() ?? true,
            reply => _client.Post(new { type = "reply", msgId = id, text = reply }));
        form.FormClosed += (_, _) => form.Dispose();
        form.Show();
    }

    private void SetIndicator(bool on)
    {
        if (!_cfg.ShowViewIndicator) return;
        if (on && _indicator == null)
        {
            _indicator = new ViewIndicator();
            _indicator.Show();
        }
        else if (!on && _indicator != null)
        {
            _indicator.Close();
            _indicator.Dispose();
            _indicator = null;
        }
    }

    // ------------------------------------------------------------ programas abertos
    private void SendProcesses()
    {
        var list = new List<object>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.SessionId != _session || p.Id == Compat.Pid) continue;
                var title = p.MainWindowTitle;
                if (string.IsNullOrWhiteSpace(title)) continue;
                list.Add(new { pid = p.Id, name = p.ProcessName, title });
            }
            catch { }
            finally { p.Dispose(); }
        }
        _client.Post(new { type = "procs", list });
    }

    private void KillProcess(int pid)
    {
        if (pid <= 0) return;
        try
        {
            using var p = Process.GetProcessById(pid);
            // só programas da sessão do aluno, nunca o próprio agente nem processos do sistema
            if (p.SessionId != _session || p.Id == Compat.Pid || p.ProcessName.Equals("ClassroomAgent", StringComparison.OrdinalIgnoreCase)) return;
            if (string.IsNullOrWhiteSpace(p.MainWindowTitle)) return;
            Log.Write($"A fechar {p.ProcessName} ({pid}) a pedido do professor");
            if (!p.CloseMainWindow() || !p.WaitForExit(3000)) p.Kill();
        }
        catch (Exception ex) { Log.Write("Fechar programa: " + ex.Message); }
        SendProcesses();
    }

    // ------------------------------------------------------------ chat, avisos, extras
    private ChatForm Chat()
    {
        if (_chat == null || _chat.IsDisposed)
            _chat = new ChatForm("Professor", text => _client.Post(new { type = "chat", text }), () => _client.Post(new { type = "hand" }));
        return _chat;
    }

    private void ReceiveChat(JsonNode n)
    {
        var text = n["text"]?.GetValue<string>() ?? "";
        if (text.Length == 0) return;
        var c = Chat();
        c.Add(text, false);
        c.Pop();
    }

    private void ShowNotice(JsonNode n)
    {
        var id = n["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N").Substring(0, 6);
        var text = n["text"]?.GetValue<string>() ?? "";
        var color = ParseColor(n["color"]?.GetValue<string>()) ?? Color.FromArgb(79, 107, 255);
        var secs = n["seconds"]?.GetValue<int>() ?? 0;
        var closable = n["closable"]?.GetValue<bool>() ?? true;
        var style = n["style"]?.GetValue<string>() ?? "banner";
        var corner = n["corner"]?.GetValue<string>() ?? "br";
        var endAction = n["endAction"]?.GetValue<string>() ?? (n["lockAtEnd"]?.GetValue<bool>() == true ? "lock" : "");
        var endSeconds = n["endSeconds"]?.GetValue<int>() ?? 0;
        _notices.RemoveAll(f => { if (f.Id == id) { f.Close(); return true; } return false; });
        var form = new NoticeForm(id, text, color, secs, closable, style, corner);
        if (secs > 0 && endAction.Length > 0)
            form.Ended += _ => RunEndAction(endAction, text, color, endSeconds);
        form.FormClosed += (_, _) => _notices.Remove(form);
        _notices.Add(form);
        form.Show();
    }

    /// <summary>
    /// Há versão nova: corre o instalador da partilha (o mesmo da GPO). Se este PC não chega à partilha (ex.: só se
    /// liga pelo reencaminhador), pede a atualização pela própria ligação. O instalador para este agente, troca os
    /// ficheiros e volta a arrancá-lo — demora segundos. Nunca a meio de um bloqueio ou partilha, e no máximo uma
    /// tentativa a cada 6 horas (para não entrar em ciclo se algo correr mal).
    /// </summary>
    private void SelfUpdate(string path, bool direct)
    {
        if (!MayUpdate() || path.Length == 0) return;
        Task.Run(() =>
        {
            // fora da thread da interface: um servidor inacessível pode demorar um minuto a responder
            var probe = Task.Run(() => { try { return File.Exists(path); } catch { return false; } });
            if (probe.Wait(10000) && probe.Result) _ui.BeginInvoke((Action)(() => LaunchUpdate(path)));
            else if (direct)
            {
                Log.Write("Sem acesso à partilha: a pedir a atualização pela ligação ao servidor");
                _client.Post(new { type = "needPackage" });
            }
            else Log.Write("Atualização: sem acesso a " + path);
        });
    }

    private static string UpdateStamp => Path.Combine(AgentConfig.Dir, "ultima-atualizacao.txt");

    private bool MayUpdate() =>
        Program.RunningAsSystem && _lock == null && _broadcast == null &&
        !(File.Exists(UpdateStamp) && DateTime.UtcNow - File.GetLastWriteTimeUtc(UpdateStamp) < TimeSpan.FromHours(6));

    private void LaunchUpdate(string exe)
    {
        if (!MayUpdate()) return;
        try
        {
            File.WriteAllText(UpdateStamp, DateTime.Now.ToString("s"));
            Log.Write("A atualizar a partir de " + exe);
            Process.Start(new ProcessStartInfo(exe, "--atualizar") { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex) { Log.Write("Atualização: " + ex.Message); }
    }

    /// <summary>Pacote de atualização recebido pela ligação: confirma-o, descompacta-o e corre o instalador.</summary>
    private void OnPackage(byte[] zip, string sha)
    {
        if (!Program.RunningAsSystem) return;
        try
        {
            if (!string.Equals(Compat.Hex(Compat.Sha256(zip)), sha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("pacote corrompido");
            // pasta só acessível ao sistema e aos administradores (permissões postas pelo instalador)
            var dir = Path.Combine(AgentConfig.Dir, "pacote");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            var leve = Path.Combine(dir, "leve");
            Directory.CreateDirectory(leve);
            using (var z = new System.IO.Compression.ZipArchive(new MemoryStream(zip)))
                foreach (var e in z.Entries.Where(e => e.Name.Length > 0))
                {
                    var dest = e.FullName == "instalar.json" ? Path.Combine(dir, "instalar.json") : Path.Combine(leve, Path.GetFileName(e.Name));
                    using var from = e.Open();
                    using var to = File.Create(dest);
                    from.CopyTo(to);
                }
            _ui.BeginInvoke((Action)(() => LaunchUpdate(Path.Combine(leve, "ClassroomAgent.exe"))));
        }
        catch (Exception ex) { Log.Write("Atualização pela ligação: " + ex.Message); }
    }

    /// <summary>O administrador editou este PC na consola: guarda a sala/nome e volta a ligar.</summary>
    private void Configure(JsonNode n)
    {
        if (!Program.RunningAsSystem) return;
        var room = n["room"]?.GetValue<string>() ?? "";
        if (room.Trim().Length == 0) return;
        _cfg.School = (n["school"]?.GetValue<string>() ?? "").Trim();
        _cfg.Room = room.Trim();
        _cfg.NameMode = n["nameMode"]?.GetValue<string>() is { Length: > 0 } m ? m : "user";
        _cfg.CustomName = n["customName"]?.GetValue<string>() ?? "";
        _cfg.HideForTeachers = n["hideForTeachers"]?.GetValue<bool>() ?? false;
        _cfg.ManualRoom = true; // a GPO não volta a mudar a sala deste PC
        try { _cfg.Save(); Log.Write($"Configuração alterada na consola: sala '{_cfg.School}/{_cfg.Room}', nome '{_cfg.NameMode}'"); }
        catch (Exception ex) { Log.Write("Configuração: " + ex.Message); }
        _client.Reconnect();
    }

    private void SetInternet(bool on)
    {
        _noInternet = !on;
        if (Program.RunningAsSystem) Classroom.SetInternet(on);
        if (!on) ShowNotice(JsonNode.Parse("{\"text\":\"🌐 A Internet foi desligada pelo professor\",\"color\":\"#2b2f44\",\"style\":\"corner\",\"seconds\":8}")!);
    }

    private void FileReceived(string path)
    {
        if (path.Length == 0) return;
        var name = Path.GetFileName(path);
        ShowNotice(JsonNode.Parse(
            $"{{\"text\":{System.Text.Json.JsonSerializer.Serialize("📁 Recebeste: " + name)},\"color\":\"#12a372\",\"style\":\"corner\",\"seconds\":10}}")!);
        Classroom.OpenFolder(Classroom.ReceivedDir, _session);
    }

    private void ShowPoll(JsonNode n)
    {
        var id = n["id"]?.GetValue<string>() ?? "";
        var options = (n["options"] as JsonArray)?.Select(o => o?.GetValue<string>() ?? "").Where(o => o.Length > 0).ToArray() ?? Array.Empty<string>();
        if (options.Length < 2) return;
        ClosePoll(id);
        var f = new PollForm(id, n["question"]?.GetValue<string>() ?? "", options,
            choice => _client.Post(new { type = "answer", poll = id, choice }));
        f.FormClosed += (_, _) => _polls.Remove(f);
        _polls.Add(f);
        f.Show();
    }

    private void ClosePoll(string id)
    {
        foreach (var f in _polls.Where(p => p.PollId == id).ToList()) { f.Close(); f.Dispose(); }
    }

    private void RunEndAction(string action, string? text, Color? color, int seconds)
    {
        switch (action)
        {
            case "lock": Lock(text, color, seconds); break;   // seconds>0 => bloqueio com contagem e desbloqueio automático
            case "logoff": Logoff(); break;
            case "message": ShowMessage(JsonNode.Parse($"{{\"from\":\"Professor\",\"title\":\"Aviso\",\"text\":{System.Text.Json.JsonSerializer.Serialize(text ?? "")},\"allowReply\":false}}")!); break;
        }
    }

    private void ClearNotices()
    {
        foreach (var f in _notices.ToList()) f.Close();
        _notices.Clear();
    }

    private void MinimizeAll()
    {
        try { InputInjector.MinimizeAll(); } catch (Exception ex) { Log.Write("Minimizar: " + ex.Message); }
    }

    private void SetMute(bool on)
    {
        try { AudioControl.SetMute(on); Log.Write(on ? "Som silenciado" : "Som reposto"); }
        catch (Exception ex) { Log.Write("Som: " + ex.Message); }
    }

    private static Color? ParseColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        hex = hex.TrimStart('#');
        if (hex.Length == 6 && int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var v))
            return Color.FromArgb(255, (v >> 16) & 255, (v >> 8) & 255, v & 255);
        return null;
    }

    // ------------------------------------------------------------ ações de sistema
    private void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")) return;
        if (Program.RunningAsSystem)
        {
            // abre no browser do aluno (como o aluno, não como SYSTEM)
            var rundll = Path.Combine(Environment.SystemDirectory, "rundll32.exe");
            Native.StartAsLoggedOnUser($"\"{rundll}\" url.dll,FileProtocolHandler {u.AbsoluteUri}", _session);
        }
        else
        {
            Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
        }
    }

    private void Logoff()
    {
        if (Program.RunningAsSystem) Native.WTSLogoffSession(IntPtr.Zero, _session, false);
        else Native.ExitWindowsEx(0, 0);
    }

    private static void Run(string exe, string args) =>
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        });

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Unlock();
            StopBroadcast();
            ClearNotices();
            _chat?.Dispose();
            _tray.Dispose();
            _keys.Dispose();
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}
