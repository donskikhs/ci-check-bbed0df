using System.Globalization;
using System.Text;

namespace Donskikh.Core;

/// <summary>
/// Свёртка текста для сравнения, как <c>SQLiteFunctions.fold</c> на Mac: без регистра и диакритики
/// («Ёлка» → «елка», «Май» → «маи», «Beyoncé» → «beyonce»), полноширинные знаки → обычные.
/// </summary>
public static class TextFold
{
    /// <summary>Обычная латиница и кириллица — сразу по таблице (поиск сворачивает медиатеку целиком).</summary>
    private static readonly char[] Cyrillic = Enumerable.Range(0x400, 0x60).Select(c => Decompose(((char)c).ToString())[0]).ToArray();

    public static string Fold(string text)
    {
        foreach (var c in text) if (c > 0x7F && c is < (char)0x400 or >= (char)0x460) return Decompose(text);
        return string.Create(text.Length, text, static (to, from) =>
        {
            for (var i = 0; i < to.Length; i++)
                to[i] = from[i] is var c && c >= 0x400 ? Cyrillic[c - 0x400] : c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
        });
    }

    private static string Decompose(string text)
    {
        string decomposed;
        try { decomposed = text.Normalize(NormalizationForm.FormKD); }
        // Оборванная пара (повреждённый тег) — заменяется знаком «�», как на Mac.
        catch (ArgumentException) { decomposed = string.Concat(text.EnumerateRunes()).Normalize(NormalizationForm.FormKD); }
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}
