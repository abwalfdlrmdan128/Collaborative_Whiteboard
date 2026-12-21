using System.Security.Cryptography;
using System.Text;

namespace SyncBoard.Agent;

/// <summary>
/// The pairing code authenticates the local browser session to this agent. The Origin check stops other WEBSITES from
/// using the agent; the pairing code additionally stops other local programs/users from driving it blindly.
/// The user types the code once in the whiteboard page; the browser remembers it.
/// </summary>
public static class PairingCode
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static string GetOrCreate(AgentOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.PairingCode)) return Format(options.PairingCode);

        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SyncBoard.Agent");
        var file = Path.Combine(dir, $"pairing-{options.LocalPort}.txt");
        try
        {
            if (File.Exists(file))
            {
                var existing = File.ReadAllText(file).Trim();
                if (existing.Length >= 8) return Format(existing);
            }
            Directory.CreateDirectory(dir);
            var code = Generate();
            File.WriteAllText(file, code);
            return code;
        }
        catch (Exception)
        {
            return Generate();   // cannot persist: valid for this run only
        }
    }

    public static string Generate()
    {
        var chars = new char[8];
        for (int i = 0; i < chars.Length; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return Format(new string(chars));
    }

    public static string Normalize(string? code)
        => new((code ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    public static string Format(string code)
    {
        var n = Normalize(code);
        return n.Length == 8 ? $"{n[..4]}-{n[4..]}" : n;
    }

    public static bool Matches(string expected, string? supplied)
    {
        var a = Encoding.UTF8.GetBytes(Normalize(expected));
        var b = Encoding.UTF8.GetBytes(Normalize(supplied));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
