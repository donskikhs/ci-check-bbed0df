using System.Text.RegularExpressions;

namespace Donskikh.Core.Models;

/// <summary>
/// Откуда показывать название и исполнителя: из тегов (по умолчанию) или из имени файла — как <c>TrackNaming</c> на Mac.
/// Теги не меняются, меняется только показ.
/// </summary>
public static partial class TrackNaming
{
    public static bool UsesFileName { get; set; }

    /// <summary>
    /// Тег испорчен: почти одни «?» — так выглядят русские буквы, записанные старой программой не в той кодировке
    /// (отчёт e8d84a). Прочитать их уже нельзя, понятнее имя файла.
    /// </summary>
    public static bool IsUnreadable(string? text)
    {
        if (text == null) return false;
        int bad = 0, letters = 0;
        foreach (var c in text)
        {
            if (c is '?' or '\uFFFD') bad++;
            else if (char.IsLetterOrDigit(c)) letters++;
        }
        return bad >= 3 && bad > letters;
    }

    /// <summary>
    /// Исполнитель и название из имени «Исполнитель - Название.mp3». Приставки диджейских пулов отбрасываются: номер,
    /// BPM и тональность в начале («101 - 7B - Исполнитель - Название», «03. Название»). Без « - » — только название.
    /// </summary>
    public static (string? Artist, string Title) Parse(string fileName)
    {
        var base0 = Path.GetFileNameWithoutExtension(fileName).Trim();
        var text = LeadingNumber().Replace(base0, "", 1);
        var parts = text.Split(" - ").Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        while (parts.Count > 1 && PrefixToken().IsMatch(parts[0])) parts.RemoveAt(0);
        if (parts.Count == 0) return (null, text.Length == 0 ? fileName : text);
        if (parts.Count == 1) return (null, parts[0]);
        return (parts[0], string.Join(" - ", parts.Skip(1)));
    }

    [GeneratedRegex(@"^\d{1,3}[.)_]\s*")]
    private static partial Regex LeadingNumber();

    [GeneratedRegex(@"^(\d{1,3}(\.\d+)?|\d{1,2}[ABab]|[A-G][#b]?m)$")]
    private static partial Regex PrefixToken();
}
