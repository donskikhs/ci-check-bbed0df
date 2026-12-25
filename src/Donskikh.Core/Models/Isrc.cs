namespace Donskikh.Core.Models;

/// <summary>Международный код записи (ISRC) — проверка, как <c>Track.normalizedISRC</c> на Mac.</summary>
public static class Isrc
{
    private static readonly char[] Separators = [';', ',', '/', '\n', '\r', '\0'];

    /// <summary>
    /// «CC-XXX-YY-NNNNN» → «CCXXXYYNNNNN»: страна — 2 буквы, владелец — 3 буквы или цифры, год и номер — 7 цифр.
    /// Несколько кодов через «;», «,», «/» или перевод строки — берётся первый верный; неверный — null.
    /// </summary>
    public static string? Normalize(string? raw)
    {
        if (raw == null) return null;
        foreach (var part in raw.Split(Separators))
        {
            var value = part.Trim().ToUpperInvariant().Replace("-", "");
            if (IsValid(value)) return value;
        }
        return null;
    }

    private static bool IsValid(string v) =>
        v.Length == 12 && v[..2].All(char.IsAsciiLetterUpper)
        && v[2..5].All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)) && v[5..].All(char.IsAsciiDigit);
}
