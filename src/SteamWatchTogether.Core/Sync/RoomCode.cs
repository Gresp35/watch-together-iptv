using System.Security.Cryptography;

namespace SteamWatchTogether.Sync;

/// <summary>Kısa oda kodları: 6 karakter, karıştırılabilen harf/rakamlar (0/O, 1/I/L) yok.</summary>
public static class RoomCode
{
    public const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    public const int Length = 6;

    public static string Generate()
    {
        Span<char> c = stackalloc char[Length];
        for (int i = 0; i < Length; i++) c[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(c);
    }

    /// <summary>Boşluk/tire/# temizler, büyük harfe çevirir (Türkçe klavye: "k7m 2qx" → "K7M2QX").</summary>
    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        return new string(input.Trim()
            .Where(ch => !char.IsWhiteSpace(ch) && ch is not ('-' or '_' or '#'))
            .Select(ch => ch switch { 'i' or 'ı' or 'İ' => 'I', _ => char.ToUpperInvariant(ch) })
            .ToArray());
    }

    public static bool IsValid(string code) => code.Length == Length && code.All(Alphabet.Contains);

    public static bool IsLobbyId(string s, out ulong id)
    {
        id = 0;
        return s.Length >= 15 && s.All(char.IsDigit) && ulong.TryParse(s, out id);
    }

    /// <summary>Gösterim: "K7M 2QX".</summary>
    public static string Pretty(string code) => IsValid(code) ? code[..3] + " " + code[3..] : code;
}
