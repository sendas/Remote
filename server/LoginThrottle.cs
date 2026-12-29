using System.Collections.Concurrent;

namespace ClassroomServer;

/// <summary>
/// Travão contra tentativas de adivinhar palavras-passe. Conta por endereço + utilizador, porque os professores de uma
/// escola podem chegar todos com o mesmo endereço (consola passada por outro servidor): o engano de um não bloqueia os
/// outros. Há também um limite, mais alto, por endereço, para quem experimenta muitos utilizadores.
/// </summary>
public sealed class LoginThrottle
{
    public const int PerUser = 5, PerAddress = 40;
    private static readonly TimeSpan Forget = TimeSpan.FromMinutes(15);

    private readonly record struct Entry(int Count, DateTimeOffset Until, DateTimeOffset Last);
    private readonly ConcurrentDictionary<string, Entry> _d = new();
    private readonly Func<DateTimeOffset> _now;

    public LoginThrottle(Func<DateTimeOffset>? now = null) => _now = now ?? (() => DateTimeOffset.UtcNow);

    private static string UserKey(string ip, string user)
    {
        var u = user.Trim().ToLowerInvariant();
        return ip + "|" + (u.Length > 64 ? u[..64] : u);
    }

    /// <summary>Segundos que faltam para poder tentar outra vez (0 = pode).</summary>
    public int Wait(string ip, string user) => Math.Max(Left(UserKey(ip, user)), Left(ip));

    private int Left(string key) =>
        _d.TryGetValue(key, out var e) && e.Until > _now() ? (int)Math.Ceiling((e.Until - _now()).TotalSeconds) : 0;

    public void Failed(string ip, string user)
    {
        Bump(UserKey(ip, user), PerUser);
        Bump(ip, PerAddress);
        if (_d.Count > 5000) // nomes inventados não podem encher a memória
            foreach (var kv in _d) if (_now() - kv.Value.Last > Forget && kv.Value.Until < _now()) _d.TryRemove(kv.Key, out _);
    }

    /// <summary>
    /// Entrou: esquece os enganos deste utilizador e desconta alguns ao endereço, para os enganos normais de muitos
    /// professores não se irem somando ao longo do dia.
    /// </summary>
    public void Succeeded(string ip, string user)
    {
        _d.TryRemove(UserKey(ip, user), out _);
        if (_d.TryGetValue(ip, out var e)) _d.TryUpdate(ip, e with { Count = Math.Max(0, e.Count - 3) }, e);
    }

    private void Bump(string key, int limit)
    {
        var now = _now();
        Entry Next(int before)
        {
            var n = before + 1;
            var wait = n >= limit ? TimeSpan.FromSeconds(Math.Min(300, 15 * Math.Pow(2, Math.Min(n - limit, 5)))) : TimeSpan.Zero;
            return new Entry(n, now + wait, now);
        }
        _d.AddOrUpdate(key, _ => Next(0), (_, e) => Next(now - e.Last > Forget ? 0 : e.Count));
    }
}
