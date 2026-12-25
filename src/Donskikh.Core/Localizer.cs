using System.Globalization;

namespace Donskikh.Core;

/// <summary>
/// Перевод подписей ядра (режимы, форматы, сообщения) на язык интерфейса. Ключ — русский текст; программа
/// при запуске подставляет свой перевод (<c>L.T</c>), а в проверках ядро говорит по-русски.
/// </summary>
public static class Localizer
{
    public static Func<string, string> Translate { get; set; } = s => s;
    public static CultureInfo Culture { get; set; } = CultureInfo.GetCultureInfo("ru-RU");

    public static string T(string russian) => Translate(russian);
    public static string F(string russian, params object?[] args) => string.Format(Culture, Translate(russian), args);
}
