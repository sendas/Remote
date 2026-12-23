using System.Collections.Concurrent;
using System.Net;
using ClassroomServer;
using Microsoft.Extensions.FileProviders;

// ------------------------------------------------------------------ comandos de linha
if (args.Length > 0 && !args[0].StartsWith("--"))
    return Cli.Run(args);

System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance); // saída de schtasks (cp850)
var cfg = ServerConfig.LoadOrCreate(out var firstRun);
var cert = Certificates.Load(cfg);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Host.UseWindowsService(o => o.ServiceName = "ClassroomServer");
// Como serviço: se ficou uma cópia antiga pendurada (a segurar a porta 8443), termina-a antes de arrancar.
if (Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService())
{
    var me = Environment.ProcessId;
    foreach (var p in System.Diagnostics.Process.GetProcessesByName("ClassroomServer"))
    {
        if (p.Id == me) continue;
        try { p.Kill(true); p.WaitForExit(10000); } catch { }
    }
}
var managedTls = cfg.TlsEngine.Equals("managed", StringComparison.OrdinalIgnoreCase) ||
                 (cfg.TlsEngine.Equals("auto", StringComparison.OrdinalIgnoreCase) &&
                  OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(10));
ManagedTls? tls = null;
if (managedTls)
{
    var (pfx, pfxPassword) = Certificates.PfxBytes(cfg);
    tls = new ManagedTls(pfx, pfxPassword,
        LoggerFactory.Create(b => b.AddConsole()).CreateLogger("Tls"));
    // o TLS gerido bloqueia uma thread por ligação: garante threads suficientes desde o início
    ThreadPool.GetMinThreads(out var w, out var io);
    ThreadPool.SetMinThreads(Math.Max(w, 300), Math.Max(io, 300));
}

builder.WebHost.ConfigureKestrel(k =>
{
    k.Listen(IPAddress.Any, cfg.Port, l =>
    {
        if (tls != null)
        {
            l.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
            l.Use(tls.Middleware);
        }
        else l.UseHttps(cert);
    });
    k.Limits.MaxRequestBodySize = 64 * 1024;
});
builder.Services.AddSingleton(cfg);
builder.Services.AddSingleton<Audit>();
builder.Services.AddSingleton<RoomCatalog>();
builder.Services.AddSingleton<PersistentState>();
builder.Services.AddSingleton<SeenStore>();
builder.Services.AddSingleton<Hub>();
// parar o serviço em poucos segundos, mesmo com ligações abertas (consola, agentes)
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));
if (cfg.AgentPipe) builder.Services.AddHostedService<PipeListener>();
builder.Services.AddSingleton(sp => new Updater(sp.GetRequiredService<ServerConfig>(), sp.GetRequiredService<ILogger<Updater>>(), sp));
builder.Services.AddHostedService(sp => sp.GetRequiredService<Updater>());
builder.Services.AddHostedService<DeployShareKeeper>();

var app = builder.Build();
Hub.CleanupOldFiles();
var log = app.Logger;
if (firstRun != null) log.LogWarning("{Msg}", firstRun);
var pin = Certificates.Pin(cert);
File.WriteAllText(Path.Combine(ServerConfig.DataDir, "certificado-pin.txt"), pin);
log.LogInformation("Consola do professor: https://{Host}:{Port}/", Dns.GetHostName(), cfg.Port);
log.LogInformation("CertificatePin para os agentes: {Pin}", pin);
log.LogInformation("Motor HTTPS: {Engine}", managedTls ? "interno (BouncyCastle)" : "Windows/sistema");

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; img-src 'self' blob: data:; connect-src 'self' wss: ws:; style-src 'self' 'unsafe-inline'; script-src 'self'";
    await next();
});

var web = new PhysicalFileProvider(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = web });
app.UseStaticFiles(new StaticFileOptions { FileProvider = web });

// ------------------------------------------------------------------ login (com travão contra força bruta)
var failures = new ConcurrentDictionary<string, (int Count, DateTimeOffset Until)>();

app.MapPost("/api/login", async (HttpContext ctx, Hub hub, Audit audit) =>
{
    var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
    if (failures.TryGetValue(ip, out var f) && f.Until > DateTimeOffset.UtcNow)
        return Results.Json(new { error = "Demasiadas tentativas. Tenta daqui a pouco." }, statusCode: 429);

    LoginRequest? req;
    try { req = await ctx.Request.ReadFromJsonAsync<LoginRequest>(); } catch { req = null; }
    if (req == null || string.IsNullOrEmpty(req.Username) || string.IsNullOrEmpty(req.Password))
        return Results.BadRequest();

    var s = hub.Login(req.Username, req.Password);
    if (s == null)
    {
        var count = (failures.TryGetValue(ip, out var prev) ? prev.Count : 0) + 1;
        var lockout = count >= 5 ? TimeSpan.FromSeconds(Math.Min(300, 15 * Math.Pow(2, count - 5))) : TimeSpan.Zero;
        failures[ip] = (count, DateTimeOffset.UtcNow + lockout);
        audit.Write(req.Username, "login-falhado", ip);
        await Task.Delay(400);
        return Results.Json(new { error = "Utilizador ou palavra-passe errados." }, statusCode: 401);
    }
    failures.TryRemove(ip, out _);
    audit.Write(s.Username, "login", ip);
    return Results.Json(new { token = s.Token, username = s.Username });
});

TeacherSession? Auth(HttpContext ctx, Hub hub) =>
    hub.ValidateToken(ctx.Request.Headers.Authorization.ToString().Replace("Bearer ", ""));

// nome e frase (públicos: aparecem na página de login)
app.MapGet("/api/brand", (ServerConfig c) => Results.Json(new { name = c.BrandName, tagline = c.BrandTagline }));
// certificado público do servidor (sem a chave privada): instalado como "confiável" no Mac/iPhone/PC,
// o browser deixa de avisar e passa a guardar a palavra-passe
app.MapGet("/certificado.cer", () => Results.File(cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert),
    "application/x-x509-ca-cert", "SalaViva-servidor.cer"));

app.MapGet("/api/me", (HttpContext ctx, Hub hub) =>
{
    var s = Auth(ctx, hub);
    return s == null ? Results.Unauthorized() : Results.Json(new
    {
        username = s.Username,
        displayName = s.Account.DisplayName,
        isAdmin = s.Account.IsAdmin,
        rooms = s.Account.Rooms,
        version = AppVersion.Version,
        buildDate = AppVersion.BuildDate,
    });
});

app.MapPost("/api/me/password", async (HttpContext ctx, Hub hub) =>
{
    var s = Auth(ctx, hub);
    if (s == null) return Results.Unauthorized();
    var b = await ctx.Request.ReadFromJsonAsync<PasswordChange>();
    var err = b == null ? "Pedido inválido." : hub.ChangeOwnPassword(s, b.Current ?? "", b.Next ?? "");
    return err == null ? Results.Ok() : Results.Json(new { error = err }, statusCode: 400);
});

// escolas e salas que este utilizador pode ver (para o menu "Sala")
app.MapGet("/api/catalog", (HttpContext ctx, Hub hub) =>
{
    var s = Auth(ctx, hub);
    return s == null ? Results.Unauthorized() : Results.Json(hub.CatalogFor(s));
});

// ---------- ficheiros para os alunos e entregas
app.MapPost("/api/files", async (HttpContext ctx, Hub hub, Audit audit) =>
{
    var s = Auth(ctx, hub);
    if (s == null) return Results.Unauthorized();
    var feat = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (feat != null && !feat.IsReadOnly) feat.MaxRequestBodySize = Hub.MaxFileBytes;
    var name = Hub.SafeName(Uri.UnescapeDataString(ctx.Request.Headers["X-File-Name"].ToString()));
    var id = Guid.NewGuid().ToString("N")[..16];
    var dir = Path.Combine(Hub.FilesDir, id);
    Directory.CreateDirectory(dir);
    var path = Path.Combine(dir, name);
    try
    {
        await using var fs = File.Create(path);
        await ctx.Request.Body.CopyToAsync(fs);
    }
    catch
    {
        // envio interrompido ou maior que o limite: não deixa restos no disco
        try { Directory.Delete(dir, true); } catch { }
        return Results.BadRequest();
    }
    var size = new FileInfo(path).Length;
    audit.Write(s.Username, "ficheiro-carregado", $"{name} ({size} bytes)");
    return Results.Json(new { id, name, size });
});

app.MapGet("/api/entregas", (HttpContext ctx, Hub hub) =>
{
    var s = Auth(ctx, hub);
    if (s == null) return Results.Unauthorized();
    var list = Directory.GetDirectories(Hub.CollectDir).OrderByDescending(d => d).Take(30).Select(d => new
    {
        batch = Path.GetFileName(d),
        files = Hub.EntregasOf(d).Where(r => Hub.CanSeeEntrega(s.Account, r))
            .Select(r => new { file = r, size = new FileInfo(Path.Combine(Hub.CollectDir, r)).Length })
            .ToArray(),
    }).Where(b => b.files.Length > 0);
    return Results.Json(list);
});

app.MapGet("/api/entregas/download", (HttpContext ctx, Hub hub, string? file, string? batch) =>
{
    var s = Auth(ctx, hub);
    if (s == null) return Results.Unauthorized();
    if (!string.IsNullOrEmpty(batch))
    {
        // ZIP num ficheiro temporário que o Windows apaga sozinho quando o envio acaba (sem tudo em memória)
        var files = Hub.VisibleEntregas(batch, s.Account);
        if (files.Count == 0) return Results.NotFound();
        var tmp = Path.Combine(Path.GetTempPath(), $"salaviva-{Guid.NewGuid():N}.zip");
        try
        {
            using (var z = System.IO.Compression.ZipFile.Open(tmp, System.IO.Compression.ZipArchiveMode.Create))
                foreach (var r in files)
                    System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(z, Path.Combine(Hub.CollectDir, r),
                        r.Substring(r.IndexOf('/') + 1), System.IO.Compression.CompressionLevel.NoCompression);
            var stream = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Delete, 81920, FileOptions.DeleteOnClose);
            return Results.File(stream, "application/zip", $"entregas-{Hub.SafeName(batch)}.zip");
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }
    var root = Path.GetFullPath(Hub.CollectDir) + Path.DirectorySeparatorChar;
    var full = Path.GetFullPath(Path.Combine(Hub.CollectDir, file ?? ""));
    if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return Results.NotFound();
    if (!Hub.CanSeeEntrega(s.Account, Path.GetRelativePath(Hub.CollectDir, full))) return Results.StatusCode(403);
    return Results.File(File.OpenRead(full), "application/zip", Path.GetFileName(full));
});

// ---------- administração: utilizadores
app.MapGet("/api/users", (HttpContext ctx, Hub hub) =>
{
    var s = Auth(ctx, hub);
    if (s == null) return Results.Unauthorized();
    return s.Account.IsAdmin ? Results.Json(hub.ListUsers()) : Results.StatusCode(403);
});

app.MapPost("/api/users", async (HttpContext ctx, Hub hub) =>
{
    var s = Auth(ctx, hub);
    if (s == null) return Results.Unauthorized();
    if (!s.Account.IsAdmin) return Results.StatusCode(403);
    var u = await ctx.Request.ReadFromJsonAsync<UserEdit>();
    if (u == null) return Results.BadRequest();
    var err = hub.SaveUser(s.Username, u.Username ?? "", u.DisplayName, u.Password, u.IsAdmin, u.Rooms, u.Create);
    return err == null ? Results.Ok() : Results.Json(new { error = err }, statusCode: 400);
});

app.MapDelete("/api/users/{name}", (string name, HttpContext ctx, Hub hub) =>
{
    var s = Auth(ctx, hub);
    if (s == null) return Results.Unauthorized();
    if (!s.Account.IsAdmin) return Results.StatusCode(403);
    var err = hub.DeleteUser(s.Username, name);
    return err == null ? Results.Ok() : Results.Json(new { error = err }, statusCode: 400);
});

// ---------- administração: escolas e salas (pastas do AD)
app.MapGet("/api/admin/rooms", (HttpContext ctx, Hub hub, RoomCatalog cat) =>
{
    var s = Auth(ctx, hub);
    if (s == null) return Results.Unauthorized();
    if (!s.Account.IsAdmin) return Results.StatusCode(403);
    var counts = hub.FolderCounts().ToDictionary(kv => kv.Key, kv => new { online = kv.Value.Online, seen = kv.Value.Seen });
    return Results.Json(new { view = cat.AdminView(), counts });
});

app.MapPost("/api/admin/rooms", async (HttpContext ctx, Hub hub, RoomCatalog cat, Audit audit) =>
{
    var s = Auth(ctx, hub);
    if (s == null) return Results.Unauthorized();
    if (!s.Account.IsAdmin) return Results.StatusCode(403);
    var b = await ctx.Request.ReadFromJsonAsync<RoomsEdit>(new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    if (b == null) return Results.BadRequest();
    cat.Save(b.Schools ?? new(), b.Folders ?? new());
    audit.Write(s.Username, "salas-alteradas", $"{b.Folders?.Count(f => f.Active)} pastas ativas");
    return Results.Ok();
});

app.MapPost("/api/logout", (HttpContext ctx, Hub hub) =>
{
    var token = ctx.Request.Headers.Authorization.ToString().Replace("Bearer ", "");
    hub.Logout(token);
    return Results.Ok();
});

// ------------------------------------------------------------------ WebSockets
app.Map("/ws/agent", async (HttpContext ctx, Hub hub) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await hub.RunAgent(ws, ctx.Connection.RemoteIpAddress?.ToString() ?? "?");
});

app.Map("/ws/teacher", async (HttpContext ctx, Hub hub) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }

    // impede que outra página web abra a consola em nome do professor
    var origin = ctx.Request.Headers.Origin.ToString();
    if (origin.Length > 0 && Uri.TryCreate(origin, UriKind.Absolute, out var o) &&
        !string.Equals(o.Authority, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(o.Host, ctx.Request.Host.Host, StringComparison.OrdinalIgnoreCase))
    {
        ctx.Response.StatusCode = 403;
        return;
    }

    var session = hub.ValidateToken(ctx.Request.Query["token"]);
    if (session == null) { ctx.Response.StatusCode = 401; return; }

    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await hub.RunTeacher(ws, ctx.Connection.RemoteIpAddress?.ToString() ?? "?", session);
});

SystemApi.Map(app);
app.Lifetime.ApplicationStarted.Register(Updater.MarkStarted);
app.Lifetime.ApplicationStopping.Register(() =>
{
    try { app.Services.GetRequiredService<SeenStore>().Flush(); } catch { }
    // garantia: se alguma ligação ou tarefa não deixar o processo terminar, sai à força ao fim de 15 s
    new Thread(() => { Thread.Sleep(15000); Environment.Exit(0); }) { IsBackground = true }.Start();
});

app.Run();
Environment.Exit(0); // não deixar threads penduradas a segurar a porta
return 0;

internal sealed record LoginRequest(string Username, string Password);
internal sealed record PasswordChange(string? Current, string? Next);
internal sealed record UserEdit(string? Username, string? DisplayName, string? Password, bool? IsAdmin, List<string>? Rooms, bool Create);
internal sealed record RoomsEdit(List<School>? Schools, List<RoomRule>? Folders);

internal static class Cli
{
    public static int Run(string[] args)
    {
        switch (args[0])
        {
            case "relay" when args.Length is 2 or 3:
                return Relay.Run(args[1], args.Length == 3 ? args[2] : null);
            case "swap-script" when args.Length == 4: // usado nos testes automáticos
                File.WriteAllText(Path.Combine(args[3], "trocar.cmd"), Updater.SwapScript(args[1], args[2], args[3]));
                return 0;
            case "set-password" when args.Length == 3:
            case "add-teacher" when args.Length >= 3:
            {
                var cfg = ServerConfig.LoadOrCreate(out var first);
                if (first != null) Console.WriteLine(first);
                var t = cfg.Teachers.FirstOrDefault(x => x.Username.Equals(args[1], StringComparison.OrdinalIgnoreCase));
                if (t == null)
                {
                    if (args[0] == "set-password") { Console.Error.WriteLine("Utilizador não existe."); return 1; }
                    t = new TeacherAccount { Username = args[1] };
                    cfg.Teachers.Add(t);
                }
                t.PasswordHash = PasswordHasher.Hash(args[2]);
                if (args.Length > 3) t.Rooms = args[3].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                else t.IsAdmin = true; // sem salas = administrador (vê tudo)
                cfg.Save();
                Console.WriteLine($"OK: {t.Username}" + (t.Rooms.Count > 0 ? $" (salas: {string.Join(", ", t.Rooms)})" : " (todas as salas)"));
                return 0;
            }
            case "remove-teacher" when args.Length == 2:
            {
                var cfg = ServerConfig.LoadOrCreate(out _);
                var n = cfg.Teachers.RemoveAll(x => x.Username.Equals(args[1], StringComparison.OrdinalIgnoreCase));
                cfg.Save();
                Console.WriteLine(n > 0 ? "Removido." : "Não encontrado.");
                return 0;
            }
            case "list-teachers":
            {
                var cfg = ServerConfig.LoadOrCreate(out _);
                foreach (var t in cfg.Teachers)
                    Console.WriteLine($"{t.Username}\t{(t.IsAdmin ? "(administrador)" : string.Join(",", t.Rooms))}");
                return 0;
            }
            case "show-pin":
            {
                var cfg = ServerConfig.LoadOrCreate(out _);
                Console.WriteLine(Certificates.Pin(Certificates.Load(cfg)));
                return 0;
            }
            case "show-key":
            {
                Console.WriteLine(ServerConfig.LoadOrCreate(out _).EnrollmentKey);
                return 0;
            }
            case "update":
            {
                var cfg = ServerConfig.LoadOrCreate(out _);
                var up = new Updater(cfg, LoggerFactory.Create(b => b.AddConsole()).CreateLogger<Updater>());
                try { Console.WriteLine(up.CheckOnce().GetAwaiter().GetResult()); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("Falha: " + ex.Message); return 1; }
            }
        }

        Console.WriteLine("""
            ClassroomServer — comandos:
              (sem argumentos)                        arranca o servidor
              add-teacher <user> <pass> [sala1,sala2] cria/atualiza professor (sem salas = todas)
              set-password <user> <pass>              muda palavra-passe
              remove-teacher <user>
              list-teachers
              show-pin                                mostra o CertificatePin para os agentes
              show-key                                mostra a EnrollmentKey para os agentes
              update                                  verifica e instala já a versão mais recente do GitHub
            """);
        return 1;
    }
}
