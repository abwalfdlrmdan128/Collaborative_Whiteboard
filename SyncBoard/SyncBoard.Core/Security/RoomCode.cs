using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SyncBoard.Core.Security;

/// <summary>Generates and validates room codes such as SB-A82K91 (cryptographically random, no ambiguous characters).</summary>
public static partial class RoomCode
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // 32 symbols, no I O 0 1
    public const string Prefix = "SB-";
    public const int Length = 6;

    [GeneratedRegex("^SB-[A-HJ-NP-Z2-9]{6}$")] private static partial Regex Pattern();

    public static string Generate()
    {
        Span<char> chars = stackalloc char[Length];
        for (int i = 0; i < Length; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return Prefix + new string(chars);
    }

    public static string Normalize(string? input) => (input ?? string.Empty).Trim().ToUpperInvariant();

    public static bool IsValid(string? code) => code != null && Pattern().IsMatch(code);
}
