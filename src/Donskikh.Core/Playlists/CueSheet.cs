using System.Globalization;
using System.Text;

namespace Donskikh.Core.Playlists;

/// <summary>
/// Разбор CUE — перенос <c>CueSheet.swift</c>: кодировки (UTF-8/16, Shift-JIS с каной, Windows-1251),
/// начало трека — INDEX 01, конец — начало следующего трека того же файла (пауза INDEX 00 остаётся
/// в конце предыдущего — ни секунды звука не теряется), последний — до конца файла.
/// </summary>
public sealed class CueSheet
{
    public sealed record Position(string File, double Seconds);

    public sealed record Track(int Number, string? Title, string? Performer, string? Songwriter, string? Isrc,
        Position? PregapStart, Position Start, double? End, double? ReplayGainTrackGain, double? ReplayGainTrackPeak)
    {
        public double? Duration => End is { } e ? Math.Max(e - Start.Seconds, 0) : null;
    }

    public string? Title { get; private set; }
    public string? Performer { get; private set; }
    public string? Genre { get; private set; }
    public string? Date { get; private set; }
    public string? Comment { get; private set; }
    public string? Catalog { get; private set; }
    public int? DiscNumber { get; private set; }
    public double? ReplayGainAlbumGain { get; private set; }
    public double? ReplayGainAlbumPeak { get; private set; }
    public List<Track> Tracks { get; private set; } = [];
    public List<string> Warnings { get; } = [];
    public string EncodingName { get; private set; } = "UTF-8";

    /// <summary>
    /// Трек или его команда отброшены при разборе (нет INDEX 01, неверный номер, повтор, FILE без имени): сколько треков
    /// на самом деле, неизвестно — Корзина такой образ не трогает. Неизвестные команды и «не аудио» сюда не относятся.
    /// </summary>
    public bool IsStructurallyIncomplete { get; private set; }

    /// <summary>Имена из команд FILE — в том числе тех, чьи треки разбор отбросил.</summary>
    public static IReadOnlyList<string> FileNames(string text) =>
        text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None).Select(Tokenize)
            .Where(t => t.Count > 1 && t[0].Equals("FILE", StringComparison.OrdinalIgnoreCase)).Select(t => t[1]).ToList();

    /// <summary>Имена файлов в порядке появления.</summary>
    public IReadOnlyList<string> Files => Tracks.Select(t => t.Start.File).Distinct().ToList();

    public int? Year => Date is { Length: >= 4 } d && int.TryParse(d[..4], out var y) && y is > 1000 and < 3000 ? y : null;

    static CueSheet() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Наибольший размер CUE: настоящий — несколько килобайт; больше — не CUE (Mac 1.1.13: размер — до чтения в память).</summary>
    public const long MaxBytes = 1 << 20;

    public static CueSheet Read(string path)
    {
        if (new FileInfo(path).Length > MaxBytes) throw new InvalidDataException("CUE больше 1 МБ — пропущен");
        return Parse(File.ReadAllBytes(path));
    }

    public static CueSheet Parse(byte[] data)
    {
        var (text, name) = Decode(data);
        var sheet = Parse(text);
        sheet.EncodingName = name;
        return sheet;
    }

    public static (string Text, string Encoding) Decode(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) return (Encoding.UTF8.GetString(data, 3, data.Length - 3), "UTF-8");
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE) return (Encoding.Unicode.GetString(data, 2, data.Length - 2), "UTF-16");
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF) return (Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2), "UTF-16");
        try { return (new UTF8Encoding(false, true).GetString(data), "UTF-8"); }
        catch (DecoderFallbackException) { }
        // Shift-JIS — только если в тексте есть кана: русский в 1251 почти никогда не даёт хирагану/катакану.
        try
        {
            var sjis = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(data);
            if (sjis.Any(c => c is >= '぀' and <= 'ヿ')) return (sjis, "Shift-JIS");
        }
        catch (DecoderFallbackException) { }
        return (Encoding.GetEncoding(1251).GetString(data), "Windows-1251");
    }

    private sealed class Pending(int number, bool isAudio)
    {
        public int Number = number;
        public bool IsAudio = isAudio;
        public string? Title, Performer, Songwriter, Isrc;
        public Position? Index00, Index01;
        public double? Gain, Peak;
    }

    public static CueSheet Parse(string text)
    {
        var sheet = new CueSheet();
        string? currentFile = null;
        Pending? pending = null;
        var collected = new List<Pending>();
        // После первой TRACK названия относятся к трекам, даже если трек отброшен.
        var inTracks = false;
        void Flush() { if (pending != null) collected.Add(pending); pending = null; }

        var lines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        for (var n = 0; n < lines.Length; n++)
        {
            var tokens = Tokenize(lines[n]);
            if (tokens.Count == 0) continue;
            var command = tokens[0].ToUpperInvariant();
            var args = tokens.Skip(1).ToList();
            var line = n + 1;
            string? Joined(int skip = 0) => NonEmpty(string.Join(' ', args.Skip(skip)));
            switch (command)
            {
                case "FILE":
                    if (args.Count == 0 || args[0].Length == 0) { sheet.Warnings.Add($"строка {line}: FILE без имени"); sheet.IsStructurallyIncomplete = true; continue; }
                    currentFile = args[0];
                    break;
                case "TRACK":
                    Flush();
                    inTracks = true;
                    if (args.Count == 0 || !int.TryParse(args[0], out var number) || number is < 1 or > 99)
                    {
                        sheet.Warnings.Add($"строка {line}: неверный номер трека");
                        sheet.IsStructurallyIncomplete = true;
                        continue;
                    }
                    pending = new Pending(number, (args.Count > 1 ? args[1].ToUpperInvariant() : "AUDIO") == "AUDIO");
                    break;
                case "INDEX":
                    if (pending == null) continue;
                    if (currentFile == null) { sheet.Warnings.Add($"строка {line}: INDEX до FILE"); sheet.IsStructurallyIncomplete = true; continue; }
                    if (args.Count < 2 || !int.TryParse(args[0], out var idx) || ParseTime(args[1]) is not { } seconds)
                    {
                        sheet.Warnings.Add($"строка {line}: неверный INDEX");
                        sheet.IsStructurallyIncomplete = true;
                        continue;
                    }
                    if (idx == 0) pending.Index00 = new Position(currentFile, seconds);
                    else if (idx == 1)
                    {
                        if (pending.Index01 != null) sheet.IsStructurallyIncomplete = true; // два начала — какое верное, неизвестно
                        pending.Index01 = new Position(currentFile, seconds);
                    }
                    break;
                case "TITLE":
                    if (pending != null) pending.Title = Joined(); else if (!inTracks) sheet.Title = Joined();
                    break;
                case "PERFORMER":
                    if (pending != null) pending.Performer = Joined(); else if (!inTracks) sheet.Performer = Joined();
                    break;
                case "SONGWRITER":
                    if (pending != null) pending.Songwriter = Joined();
                    break;
                case "ISRC":
                    if (pending != null) pending.Isrc = args.FirstOrDefault();
                    break;
                case "CATALOG":
                    sheet.Catalog = args.FirstOrDefault();
                    break;
                case "REM":
                {
                    if (args.Count == 0) continue;
                    var value = Joined(1);
                    switch (args[0].ToUpperInvariant())
                    {
                        case "GENRE": if (!inTracks) sheet.Genre = value; break;
                        case "DATE": if (!inTracks) sheet.Date = value; break;
                        case "COMMENT": if (!inTracks) sheet.Comment = value; break;
                        case "DISCNUMBER": if (!inTracks && int.TryParse(value, out var disc)) sheet.DiscNumber = disc; break;
                        case "REPLAYGAIN_ALBUM_GAIN": sheet.ReplayGainAlbumGain = Decibels(value); break;
                        case "REPLAYGAIN_ALBUM_PEAK": sheet.ReplayGainAlbumPeak = Number(value); break;
                        case "REPLAYGAIN_TRACK_GAIN": if (pending != null) pending.Gain = Decibels(value); break;
                        case "REPLAYGAIN_TRACK_PEAK": if (pending != null) pending.Peak = Number(value); break;
                    }
                    break;
                }
                case "PREGAP" or "POSTGAP" or "FLAGS" or "CDTEXTFILE":
                    break; // паузы — тишина, которой нет в файле
                default:
                    sheet.Warnings.Add($"строка {line}: неизвестная команда {command}");
                    break;
            }
        }
        Flush();

        var tracks = new List<Track>();
        var used = new HashSet<int>();
        foreach (var item in collected)
        {
            if (!item.IsAudio) { sheet.Warnings.Add($"трек {item.Number}: не аудио"); continue; }
            if (item.Index01 is not { } start) { sheet.Warnings.Add($"трек {item.Number}: нет INDEX 01"); sheet.IsStructurallyIncomplete = true; continue; }
            if (!used.Add(item.Number)) { sheet.Warnings.Add($"трек {item.Number}: номер повторяется"); sheet.IsStructurallyIncomplete = true; continue; }
            tracks.Add(new Track(item.Number, item.Title, item.Performer, item.Songwriter, item.Isrc, item.Index00, start, null, item.Gain, item.Peak));
        }
        var valid = new List<Track>();
        foreach (var t in tracks)
        {
            var previous = valid.LastOrDefault(v => v.Start.File == t.Start.File);
            if (previous != null && t.Start.Seconds <= previous.Start.Seconds)
            {
                sheet.Warnings.Add($"трек {t.Number}: INDEX 01 не позже предыдущего трека");
                sheet.IsStructurallyIncomplete = true;
                continue;
            }
            valid.Add(t);
        }
        for (var i = 0; i < valid.Count; i++)
        {
            var next = valid.Skip(i + 1).FirstOrDefault(v => v.Start.File == valid[i].Start.File);
            valid[i] = valid[i] with { End = next?.Start.Seconds };
        }
        sheet.Tracks = valid;
        return sheet;
    }

    /// <summary>«мм:сс:кк» → секунды (кадры CD — 1/75 с); минуты бывают больше 99.</summary>
    public static double? ParseTime(string text)
    {
        var parts = text.Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[0], out var m) || !int.TryParse(parts[1], out var s) || !int.TryParse(parts[2], out var f)) return null;
        if (m < 0 || s is < 0 or >= 60 || f is < 0 or >= 75) return null;
        return m * 60 + s + f / 75.0;
    }

    private static double? Decibels(string? text) =>
        Number(text?.Replace("dB", "", StringComparison.OrdinalIgnoreCase).Trim());

    private static double? Number(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static string? NonEmpty(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>Слова строки; текст в кавычках — одно слово (кавычки снимаются).</summary>
    public static List<string> Tokenize(string line)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        bool quoted = false, has = false;
        foreach (var c in line)
        {
            if (c == '"') { quoted = !quoted; has = true; }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (has) tokens.Add(current.ToString());
                current.Clear();
                has = false;
            }
            else { current.Append(c); has = true; }
        }
        if (has) tokens.Add(current.ToString());
        return tokens;
    }
}
