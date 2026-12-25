using System.Globalization;
using System.Text;

namespace Donskikh.Core;

/// <summary>
/// Свёртка текста для сравнения, как <c>SQLiteFunctions.fold</c> на Mac: без регистра и диакритики
/// («Ёлка» → «елка», «Beyoncé» → «beyonce»), полноширинные знаки → обычные.
/// </summary>
public static class TextFold
{
    public static string Fold(string text)
    {
        if (text.Length == 0) return text;
        var ascii = true;
        foreach (var c in text) if (c > 0x7F) { ascii = false; break; }
        if (ascii) return text.ToLowerInvariant();
        var decomposed = text.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}
