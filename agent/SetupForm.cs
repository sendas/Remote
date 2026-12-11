using System.Diagnostics;
using System.Drawing;
using System.Security.Principal;
using System.Windows.Forms;

namespace ClassroomAgent;

/// <summary>
/// Assistente de instalação manual: abre-se ao fazer duplo clique no ClassroomAgent.exe
/// (ex.: \\SERVIDOR\SalaDeAula$\leve\ClassroomAgent.exe). Instala neste PC na sala escolhida,
/// mesmo que o MAC não esteja no AD, e deixa escolher o nome que aparece na consola.
/// </summary>
internal sealed class SetupForm : Form
{
    private readonly InstallConfig? _cfg;
    private readonly ComboBox _school = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 300 };
    private readonly ComboBox _room = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 300 };
    private readonly RadioButton _rUser = new() { Text = "Nome completo de quem inicia sessão (do domínio)", AutoSize = true, Checked = true };
    private readonly RadioButton _rLogin = new() { Text = "Nome de início de sessão (ex.: a12345)", AutoSize = true };
    private readonly RadioButton _rPc = new() { Text = "Nome do computador (" + Environment.MachineName + ")", AutoSize = true };
    private readonly RadioButton _rCustom = new() { Text = "Outro nome:", AutoSize = true };
    private readonly TextBox _custom = new() { Width = 220, Enabled = false };
    private readonly CheckBox _hide = new() { Text = "PC partilhado: só aparece na consola quando é um aluno a usá-lo\n(quando é um professor a usá-lo, fica escondido)", AutoSize = true };
    private readonly Button _go = new() { Text = "Instalar neste computador", AutoSize = true, Padding = new Padding(8, 4, 8, 4) };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(460, 0) };

    public SetupForm()
    {
        Text = "SalaViva — instalar neste computador";
        Font = new Font("Segoe UI", 10f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);
        try { Icon = AppIcon.Get(); } catch { }

        _cfg = Installer.TryLoadConfig();

        var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        Controls.Add(flow);
        flow.Controls.Add(new Label { Text = "Computador: " + Environment.MachineName, AutoSize = true, Font = new Font(Font, FontStyle.Bold) });

        flow.Controls.Add(new Label { Text = "Escola", AutoSize = true, Margin = new Padding(0, 12, 0, 0) });
        flow.Controls.Add(_school);
        flow.Controls.Add(new Label { Text = "Sala (nome da pasta no AD ou outro nome)", AutoSize = true, Margin = new Padding(0, 8, 0, 0) });
        flow.Controls.Add(_room);

        var names = new GroupBox { Text = "Nome que aparece na consola", AutoSize = true, Margin = new Padding(0, 12, 0, 0), Padding = new Padding(8) };
        var nf = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        var customRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        customRow.Controls.Add(_rCustom);
        customRow.Controls.Add(_custom);
        nf.Controls.AddRange(new Control[] { _rUser, _rLogin, _rPc, customRow });
        names.Controls.Add(nf);
        flow.Controls.Add(names);
        _rCustom.CheckedChanged += (_, _) => { _custom.Enabled = _rCustom.Checked; if (_rCustom.Checked) _custom.Focus(); };

        _hide.Margin = new Padding(0, 10, 0, 0);
        flow.Controls.Add(_hide);
        flow.Controls.Add(_go);
        _go.Margin = new Padding(0, 14, 0, 0);
        flow.Controls.Add(_status);
        AcceptButton = _go;
        _go.Click += (_, _) => Install();

        Fill();
    }

    private void Fill()
    {
        foreach (var s in new[] { "EBVG", "ESEQ", "EBPN" }) _school.Items.Add(s);
        if (_cfg == null)
        {
            _status.ForeColor = Color.Firebrick;
            _status.Text = "Não encontro o instalar.json. Abre este programa a partir da partilha do servidor:\n" +
                           @"\\SERVIDOR\SalaDeAula$\leve\ClassroomAgent.exe";
            _go.Enabled = false;
            return;
        }
        _school.TextChanged += (_, _) => FillRooms();

        // valores já instalados, ou a sala encontrada pelo MAC no AD
        AgentConfig? atual = null;
        try { if (File.Exists(AgentConfig.FilePath)) atual = AgentConfig.Load(); } catch { }
        if (atual != null && atual.Room.Length > 0)
        {
            _school.Text = atual.School;
            _room.Text = atual.Room;
            (atual.NameMode switch { "login" => _rLogin, "pc" => _rPc, "custom" => _rCustom, _ => _rUser }).Checked = true;
            _custom.Text = atual.CustomName;
            _hide.Checked = atual.HideForTeachers;
            _status.Text = "Este PC já tem o agente (sala " + atual.Room + "). Instalar outra vez atualiza-o.";
        }
        else if (Installer.SuggestRoom(_cfg) is { } sug)
        {
            _school.Text = sug.School;
            _room.Text = sug.Folder;
            _status.Text = "Sala encontrada pelo MAC deste PC no AD: " + sug.School + "/" + sug.Folder;
        }
        FillRooms();
    }

    private void FillRooms()
    {
        if (_cfg == null) return;
        var keep = _room.Text;
        _room.Items.Clear();
        var school = _school.Text.Trim();
        foreach (var s in _cfg.Salas.Where(x => !string.IsNullOrWhiteSpace(x) && x != "*"))
        {
            var i = s.IndexOf('/');
            if (i > 0 && !s.Substring(0, i).Equals(school, StringComparison.OrdinalIgnoreCase)) continue;
            _room.Items.Add(i > 0 ? s.Substring(i + 1) : s);
        }
        _room.Text = keep;
    }

    private void Install()
    {
        if (_room.Text.Trim().Length == 0) { MessageBox.Show(this, "Escolhe ou escreve a sala.", Text); return; }
        if (_rCustom.Checked && _custom.Text.Trim().Length == 0) { MessageBox.Show(this, "Escreve o nome a mostrar.", Text); return; }
        var opt = new ManualInstall
        {
            School = _school.Text.Trim(),
            Room = _room.Text.Trim(),
            NameMode = _rLogin.Checked ? "login" : _rPc.Checked ? "pc" : _rCustom.Checked ? "custom" : "user",
            CustomName = _rCustom.Checked ? _custom.Text.Trim() : "",
            HideForTeachers = _hide.Checked,
        };
        _go.Enabled = false;
        _status.ForeColor = SystemColors.ControlText;
        _status.Text = "A instalar… (até 30 segundos)";
        var t = new Thread(() =>
        {
            var started = DateTime.Now;
            var code = Installer.Run(manual: opt);
            void Show(Color c, string text) => BeginInvoke(new Action(() => { _status.ForeColor = c; _status.Text = text; }));
            if (code != 0)
            {
                Show(Color.Firebrick, "✖ ERRO: " + Installer.LastMessage);
                BeginInvoke(new Action(() => _go.Enabled = true));
                return;
            }
            Show(SystemColors.ControlText, "✔ " + Installer.LastMessage + "\n⏳ A verificar a ligação ao servidor (até 40 s)…");
            // espera que o agente diga "Ligado a" (ou "falhou") no registo, depois de instalado
            var log = Path.Combine(AgentConfig.Dir, "agent.log");
            string verdict = "", detail = "";
            for (var i = 0; i < 40 && verdict == ""; i++)
            {
                Thread.Sleep(1000);
                try
                {
                    if (!File.Exists(log)) continue;
                    var recent = File.ReadAllLines(log).Where(l => l.Length > 19 &&
                        DateTime.TryParseExact(l.Substring(0, 19), "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t) && t >= started.AddSeconds(-2)).ToList();
                    if (recent.Any(l => l.Contains("Ligado a"))) verdict = "ok";
                    else if (i >= 25 && recent.Any(l => l.Contains("falhou")))
                    {
                        verdict = "erro";
                        // um motivo por caminho (rede da escola e HTTPS), já explicado
                        detail = string.Join("\n", recent.Where(l => l.Contains("falhou"))
                            .Select(l => Explain(l.Substring(l.IndexOf("Ligação a", StringComparison.Ordinal) >= 0 ? l.IndexOf("Ligação a", StringComparison.Ordinal) : 0)))
                            .Reverse().GroupBy(x => x.Split(':')[0]).Select(g => "• " + g.First()).Take(3));
                    }
                }
                catch { }
            }
            var sc = "";
            try
            {
                var psi = new ProcessStartInfo("sc.exe", "query ClassroomAgent") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                using var p = Process.Start(psi)!; sc = p.StandardOutput.ReadToEnd(); p.WaitForExit(5000);
            }
            catch { }
            if (verdict == "ok")
                Show(Color.SeaGreen, "✔ Instalado e LIGADO ao servidor.\nO PC já aparece na consola, na sala " + opt.Room + ". Podes fechar esta janela.");
            else if (!sc.Contains("RUNNING"))
                Show(Color.Firebrick, "✖ Instalado, mas o serviço do agente NÃO está a correr.\nReinicia o PC e corre este assistente outra vez.");
            else
                Show(Color.Firebrick, "✖ Instalado, mas o PC ainda NÃO conseguiu ligar ao servidor.\n" +
                     (detail.Length > 0 ? "Motivo: " + detail : "Sem resposta do servidor ao fim de 40 s.") +
                     "\nTira uma fotografia a esta janela e envia-a.");
            BeginInvoke(new Action(() => _go.Enabled = true));
        }) { IsBackground = true };
        t.Start();
    }

    /// <summary>Acrescenta uma explicação em português aos erros de ligação mais comuns.</summary>
    private static string Explain(string line)
    {
        var l = line.ToLowerInvariant();
        var why =
            l.Contains("pipe://") && (l.Contains("acesso") || l.Contains("access") || l.Contains("denied") || l.Contains("negado"))
                ? " → o servidor recusou este PC: está no domínio da escola?" :
            l.Contains("pipe://") && (l.Contains("timeout") || l.Contains("tempo") || l.Contains("timed out"))
                ? " → a rede deste PC não chega ao servidor pela partilha de ficheiros (porta 445)." :
            l.Contains("pipe://") && (l.Contains("network path") || l.Contains("caminho de rede") || l.Contains("not found"))
                ? " → não encontra o servidor: o PC está na rede da escola?" :
            l.Contains("wss://") && l.Contains("windows 7")
                ? " (normal no Windows 7)" :
            l.Contains("wss://") && (l.Contains("unable to connect") || l.Contains("não foi possível") || l.Contains("timed out") || l.Contains("tempo"))
                ? " → a rede deste PC não chega ao servidor pela porta 8443." : "";
        return line + why;
    }

    /// <summary>Abre o assistente, pedindo primeiro permissões de administrador se for preciso.</summary>
    public static int Run()
    {
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
        {
            try
            {
                Process.Start(new ProcessStartInfo(Compat.ExePath) { Verb = "runas", UseShellExecute = true });
            }
            catch
            {
                MessageBox.Show("É preciso uma conta de administrador para instalar.", "SalaViva");
            }
            return 0;
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new SetupForm());
        return 0;
    }
}
