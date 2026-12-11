using System.Diagnostics;
using System.Security.Cryptography;

namespace ClassroomAgent;

/// <summary>Pequenas funções que existem no .NET 8 mas não no .NET Framework (versão para Windows 7/8.1).</summary>
internal static class Compat
{
    private static readonly Random Rng = new();

    public static int RandomNext(int max)
    {
        lock (Rng) return Rng.Next(max);
    }

    public static string Hex(byte[] data) => BitConverter.ToString(data).Replace("-", "");

    /// <summary>SubjectPublicKeyInfo (DER) de uma chave RSA a partir do RSAPublicKey (para o pin no .NET Framework).</summary>
    public static byte[] RsaSpki(byte[] rsaPublicKey)
    {
        byte[] Tlv(byte tag, byte[] v)
        {
            var len = v.Length;
            byte[] l = len < 0x80 ? new[] { (byte)len }
                : len < 0x100 ? new byte[] { 0x81, (byte)len }
                : len < 0x10000 ? new byte[] { 0x82, (byte)(len >> 8), (byte)len }
                : new byte[] { 0x83, (byte)(len >> 16), (byte)(len >> 8), (byte)len };
            var r = new byte[1 + l.Length + v.Length];
            r[0] = tag; l.CopyTo(r, 1); v.CopyTo(r, 1 + l.Length);
            return r;
        }
        var alg = new byte[] { 0x30, 0x0D, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x01, 0x05, 0x00 };
        var bits = new byte[rsaPublicKey.Length + 1];
        rsaPublicKey.CopyTo(bits, 1);
        var bitString = Tlv(0x03, bits);
        var body = new byte[alg.Length + bitString.Length];
        alg.CopyTo(body, 0); bitString.CopyTo(body, alg.Length);
        return Tlv(0x30, body);
    }

    public static byte[] Sha256(byte[] data)
    {
        using var h = SHA256.Create();
        return h.ComputeHash(data);
    }

    public static byte[] Sha1(byte[] data)
    {
        using var h = SHA1.Create();
        return h.ComputeHash(data);
    }

    public static string ExePath => Process.GetCurrentProcess().MainModule!.FileName!;

    public static int Pid => Process.GetCurrentProcess().Id;
}

internal static class CompatMath
{
    public static int Clamp(int v, int min, int max) => v < min ? min : v > max ? max : v;
    public static double Clamp(double v, double min, double max) => v < min ? min : v > max ? max : v;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    /// <summary>Milissegundos monótonos (substitui Environment.TickCount64).</summary>
    public static long Ticks => Clock.ElapsedMilliseconds;
}
