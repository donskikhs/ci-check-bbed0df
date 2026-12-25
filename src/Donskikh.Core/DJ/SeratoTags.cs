using System.Text;

namespace Donskikh.Core.DJ;

/// <summary>
/// Теги Serato DJ — перенос <c>SeratoBeatGrid.swift</c> и <c>SeratoMarkers.swift</c> (байт в байт тот же формат).
/// <list type="bullet">
/// <item>Сетка («Serato BeatGrid»): <c>01 00</c>, число маркеров (UInt32 BE), маркеры; плеер берёт сетку с постоянным
/// темпом — один маркер (первая доля Float32 + темп Float32).</item>
/// <item>Метки («Serato Markers2»): <c>01 01</c> + base64 (строки по 72 знака, без «=») → <c>01 01</c> + записи
/// «имя\0, длина (BE), данные» + 00. <c>CUE</c>: 00, ячейка, мс, 00, RGB, 00 00, имя\0. <c>LOOP</c>: 00, ячейка, начало,
/// конец (мс), FF×4, ARGB, 00, закреплена, имя\0. Прочие записи (COLOR, BPMLOCK…) при записи сохраняются.</item>
/// </list>
/// Где лежат: MP3 — кадр ID3 GEOB; FLAC — комментарий SERATO_MARKERS_V2 / SERATO_BEATGRID (base64 обёртки GEOB);
/// M4A — атомы <c>----:com.serato.dj:markersv2</c> и <c>beatgrid</c> (только чтение).
/// </summary>
public static class SeratoTags
{
    public const string MarkersDescription = "Serato Markers2";
    public const string BeatGridDescription = "Serato BeatGrid";
    public const string MarkersFlacKey = "SERATO_MARKERS_V2";
    public const string BeatGridFlacKey = "SERATO_BEATGRID";
    public const string MimeType = "application/octet-stream";

    public sealed record Entry(string Name, byte[] Data);
    public readonly record struct Grid(double FirstBeat, double Bpm);

    // ── Сетка ────────────────────────────────────────────────────────────────

    public static Grid? ParseBeatGrid(ReadOnlySpan<byte> b)
    {
        if (b.Length < 6 || b[0] != 1 || b[1] != 0) return null;
        // Только постоянный темп: ровно один маркер.
        if (U32(b, 2) != 1 || b.Length < 14) return null;
        double position = BitConverter.Int32BitsToSingle((int)U32(b, 6)), bpm = BitConverter.Int32BitsToSingle((int)U32(b, 10));
        if (!double.IsFinite(position) || position < 0 || !double.IsFinite(bpm) || bpm < 40 || bpm > 300) return null;
        return new Grid(position, bpm);
    }

    public static byte[] EncodeBeatGrid(Grid grid) =>
        [1, 0, .. Be32(1), .. Be32((uint)BitConverter.SingleToInt32Bits((float)grid.FirstBeat)),
            .. Be32((uint)BitConverter.SingleToInt32Bits((float)grid.Bpm)), 0];

    // ── Метки ────────────────────────────────────────────────────────────────

    public static List<Entry> EntriesFromGeob(ReadOnlySpan<byte> data)
    {
        if (data.Length <= 2 || data[0] != 1 || data[1] != 1) return [];
        var end = data[2..].IndexOf((byte)0);
        var text = Encoding.UTF8.GetString(end < 0 ? data[2..] : data.Slice(2, end));
        return DecodeBase64(text) is { } payload ? EntriesFromPayload(payload) : [];
    }

    /// <param name="damaged">Обрыв посреди записи; не задано — разобранное до него.</param>
    public static List<Entry> EntriesFromPayload(ReadOnlySpan<byte> b, Action? damaged = null)
    {
        var result = new List<Entry>();
        if (b.Length < 2 || b[0] != 1 || b[1] != 1) return result;
        var i = 2;
        while (i < b.Length)
        {
            var nameEnd = b[i..].IndexOf((byte)0);
            if (nameEnd == 0) break;
            if (nameEnd < 0) { damaged?.Invoke(); break; }
            var name = Encoding.UTF8.GetString(b.Slice(i, nameEnd));
            var lengthStart = i + nameEnd + 1;
            if (lengthStart + 4 > b.Length) { damaged?.Invoke(); break; }
            var length = (long)U32(b, lengthStart);
            var dataStart = lengthStart + 4;
            if (dataStart + length > b.Length) { damaged?.Invoke(); break; }
            result.Add(new Entry(name, b.Slice(dataStart, (int)length).ToArray()));
            i = dataStart + (int)length;
        }
        return result;
    }

    public static List<CuePoint> CuesFromEntries(IEnumerable<Entry> entries, long trackId)
    {
        var result = new List<CuePoint>();
        foreach (var e in entries)
        {
            var d = e.Data;
            if (e.Name == "CUE" && d.Length >= 13)
                result.Add(new CuePoint
                {
                    TrackId = trackId, Kind = CueKind.Hot, Slot = d[1], Start = U32(d, 2) / 1000.0,
                    Name = Text(d, 12), Color = $"{d[7]:X2}{d[8]:X2}{d[9]:X2}", Origin = CueOrigin.Serato,
                });
            else if (e.Name == "LOOP" && d.Length >= 21)
                result.Add(new CuePoint
                {
                    TrackId = trackId, Kind = CueKind.Loop, Slot = d[1], Start = U32(d, 2) / 1000.0, End = U32(d, 6) / 1000.0,
                    Name = Text(d, 20), Origin = CueOrigin.Serato,
                });
        }
        return result.Where(c => c.Slot is >= 0 and < CuePoint.SlotCount).ToList();
    }

    public static List<CuePoint> CuesFromGeob(ReadOnlySpan<byte> data, long trackId) => CuesFromEntries(EntriesFromGeob(data), trackId);

    /// <summary>Данные GEOB: 01 01 + base64 + нули до 470 байт, как пишет Serato. Прочие записи <paramref name="keeping"/> сохраняются.</summary>
    public static byte[] GeobData(IEnumerable<CuePoint> cues, IEnumerable<Entry>? keeping = null) => GeobData(Payload(cues, keeping));

    private static byte[] GeobData(byte[] payload)
    {
        var bytes = new List<byte> { 1, 1 };
        bytes.AddRange(Encoding.UTF8.GetBytes(EncodeBase64(payload)));
        if (bytes.Count < 470) bytes.AddRange(new byte[470 - bytes.Count]); else bytes.Add(0);
        return [.. bytes];
    }

    public static byte[] Payload(IEnumerable<CuePoint> cues, IEnumerable<Entry>? keeping = null)
    {
        var others = (keeping ?? []).Where(e => e.Name is not ("CUE" or "LOOP")).ToList();
        var entries = new List<Entry>();
        if (!others.Any(e => e.Name == "COLOR")) entries.Add(new Entry("COLOR", [0, 0xFF, 0xFF, 0xFF]));
        entries.AddRange(others.Where(e => e.Name == "COLOR"));
        entries.AddRange(cues.OrderBy(c => CuePoint.KindText(c.Kind), StringComparer.Ordinal).ThenBy(c => c.Slot).Select(EntryOf).OfType<Entry>());
        entries.AddRange(others.Where(e => e.Name != "COLOR"));
        return PayloadOf(entries);
    }

    /// <summary>Запись CUE или LOOP; петля без конца — null.</summary>
    internal static Entry? EntryOf(CuePoint cue)
    {
        var name = Encoding.UTF8.GetBytes(cue.Name ?? "");
        var slot = (byte)Math.Clamp(cue.Slot, 0, 255);
        if (cue.Kind == CueKind.Hot) return new Entry("CUE", [0, slot, .. Be32(Ms(cue.Start)), 0, .. Rgb(cue.DisplayColor), 0, 0, .. name, 0]);
        return cue.End is not { } end ? null
            : new Entry("LOOP", [0, slot, .. Be32(Ms(cue.Start)), .. Be32(Ms(end)), 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x27, 0xAA, 0xE1, 0x00, 0x00, .. name, 0]);
    }

    private static uint Ms(double seconds) => (uint)Math.Clamp(Math.Round(Math.Max(seconds, 0) * 1000, MidpointRounding.AwayFromZero), 0, uint.MaxValue);

    private static byte[] PayloadOf(IEnumerable<Entry> entries)
    {
        var payload = new List<byte> { 1, 1 };
        foreach (var e in entries)
        {
            payload.AddRange(Encoding.UTF8.GetBytes(e.Name));
            payload.Add(0);
            payload.AddRange(Be32((uint)e.Data.Length));
            payload.AddRange(e.Data);
        }
        payload.Add(0);
        return [.. payload];
    }

    /// <summary>FLAC и M4A: base64 от «MIME\0 имя\0 описание\0 данные GEOB».</summary>
    public static string WrappedBase64(IEnumerable<CuePoint> cues, IEnumerable<Entry>? keeping = null) => WrappedBase64(GeobData(cues, keeping));

    private static string WrappedBase64(byte[] geob)
    {
        var body = new List<byte>(Encoding.UTF8.GetBytes(MimeType)) { 0, 0 };
        body.AddRange(Encoding.UTF8.GetBytes(MarkersDescription));
        body.Add(0);
        body.AddRange(geob);
        return EncodeBase64([.. body]);
    }

    /// <summary>«MIME\0 имя\0 описание\0 данные» → данные.</summary>
    public static byte[]? UnwrapGeobBody(byte[] data)
    {
        var index = 0;
        for (var k = 0; k < 3; k++)
        {
            var end = Array.IndexOf(data, (byte)0, index);
            if (end < 0) return null;
            index = end + 1;
        }
        return data[index..];
    }

    /// <summary>base64 в стиле Serato: переносы строк, без «=».</summary>
    public static byte[]? DecodeBase64(string text)
    {
        var clean = new string(text.Where(c => !char.IsWhiteSpace(c) && c != '\0').ToArray());
        clean += (clean.Length % 4) switch { 1 => "A==", 2 => "==", 3 => "=", _ => "" };
        try { return Convert.FromBase64String(clean); }
        catch (FormatException) { return null; }
    }

    public static string EncodeBase64(byte[] data)
    {
        var text = Convert.ToBase64String(data).Replace("=", "");
        var lines = new List<string>();
        for (var i = 0; i < text.Length; i += 72) lines.Add(text.Substring(i, Math.Min(72, text.Length - i)));
        return string.Join("\n", lines);
    }

    // ── Файлы ────────────────────────────────────────────────────────────────

    /// <summary>Сетка Serato из тегов файла (null — нет или темп меняется).</summary>
    public static Grid? ReadBeatGrid(TagLib.File file)
    {
        try
        {
            if (Geob(file, BeatGridDescription) is { } data)
            {
                // Сетку пишет только Serato — в своей шкале (39 мс у MP3 от LAME).
                if (ParseBeatGrid(data) is not { } grid || SeratoTimeline.Shift(file.Name) is not (> 0 and var shift)) return ParseBeatGrid(data);
                // Раньше начала файла — на целый такт вперёд: «раз» остаётся сильной долей.
                var first = grid.FirstBeat - shift;
                return grid with { FirstBeat = first < 0 ? first + 240 / grid.Bpm : first };
            }
            if (Wrapped(file, BeatGridFlacKey, "beatgrid") is { } wrapped) return ParseBeatGrid(UnwrapGeobBody(wrapped) ?? wrapped);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException) { }
        return null;
    }

    /// <summary>Метки файла во времени плеера.</summary>
    /// <param name="strict">Файл не прочитан — исключение, а не «меток нет»: иначе запись затёрла бы метки Serato.</param>
    public static List<CuePoint> ReadCues(string path, long trackId, bool strict = false)
    {
        try { return [.. SeratoMarkup.Load(path, trackId).Cues]; }
        catch (Exception ex) when (!strict && ex is (IOException or UnauthorizedAccessException)) { return []; }
    }

    public static bool CanWrite(string path) => Path.GetExtension(path).ToLowerInvariant() is ".mp3" or ".flac";

    /// <summary>Все метки файла — ровно <paramref name="cues"/> (без сверки с медиатекой; она — в <c>SeratoCueSync</c>).</summary>
    /// <returns>Версия файла после записи.</returns>
    public static Tags.FileStamp WriteCues(string path, IReadOnlyCollection<CuePoint> cues)
    {
        if (!CanWrite(path)) throw new NotSupportedException($"Метки Serato в «{Path.GetExtension(path)}» не записываются");
        var now = SeratoMarkup.Load(path);
        return now.Replace(path, now.With(cues.ToDictionary(c => new CueCell(c.Kind, c.Slot)), new HashSet<CueCell>(), 0));
    }

    /// <summary>Записи — в теги этого файла (вызывать для копии, см. <see cref="Tags.SafeRewrite"/>).</summary>
    internal static void WriteEntries(string path, IEnumerable<Entry> entries)
    {
        var geob = GeobData(PayloadOf(entries));
        using var file = TagLib.File.Create(path);
        if (Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            var id3 = (TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2, true);
            foreach (var frame in id3.GetFrames<TagLib.Id3v2.AttachmentFrame>().ToList())
                if (frame.Type == TagLib.PictureType.NotAPicture && frame.Description is (MarkersDescription or SeratoTimeline.MarkDescription)) id3.RemoveFrame(frame);
            foreach (var (description, data) in new[] { (MarkersDescription, geob), (SeratoTimeline.MarkDescription, new byte[] { 1 }) })
                id3.AddFrame(new TagLib.Id3v2.AttachmentFrame
                {
                    Type = TagLib.PictureType.NotAPicture, MimeType = MimeType, Description = description, Filename = "",
                    Data = new TagLib.ByteVector(data), TextEncoding = TagLib.StringType.Latin1,
                });
        }
        else ((TagLib.Ogg.XiphComment)file.GetTag(TagLib.TagTypes.Xiph, true)).SetField(MarkersFlacKey, WrappedBase64(geob));
        file.Save();
    }

    /// <summary>В файле эти метки выглядят одинаково (ячейка, место до миллисекунды, имя, цвет hot cue).</summary>
    public static bool SameCues(IEnumerable<CuePoint> a, IEnumerable<CuePoint> b) => Payload(a).AsSpan().SequenceEqual(Payload(b));

    private static byte[]? Geob(TagLib.File file, string description)
    {
        if (file.GetTag(TagLib.TagTypes.Id3v2, false) is not TagLib.Id3v2.Tag id3) return null;
        foreach (var frame in id3.GetFrames<TagLib.Id3v2.AttachmentFrame>())
            if (frame.Type == TagLib.PictureType.NotAPicture && frame.Description == description) return frame.Data.Data;
        return null;
    }

    private static byte[]? Wrapped(TagLib.File file, string flacKey, string mp4Name)
    {
        string? text = null;
        if (file.GetTag(TagLib.TagTypes.Xiph, false) is TagLib.Ogg.XiphComment xiph) text = xiph.GetFirstField(flacKey);
        if (string.IsNullOrEmpty(text) && file.GetTag(TagLib.TagTypes.Apple, false) is TagLib.Mpeg4.AppleTag apple)
            text = apple.GetDashBox("com.serato.dj", mp4Name);
        return string.IsNullOrEmpty(text) ? null : DecodeBase64(text);
    }

    private static uint U32(ReadOnlySpan<byte> b, int i) => (uint)(b[i] << 24 | b[i + 1] << 16 | b[i + 2] << 8 | b[i + 3]);
    private static byte[] Be32(uint v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];
    private static byte[] Rgb(string hex)
    {
        var v = uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var x) ? x : 0xCC0000u;
        return [(byte)(v >> 16), (byte)(v >> 8), (byte)v];
    }
    private static string? Text(byte[] d, int offset)
    {
        if (offset >= d.Length) return null;
        var end = Array.IndexOf(d, (byte)0, offset);
        var s = Encoding.UTF8.GetString(d, offset, (end < 0 ? d.Length : end) - offset);
        return s.Length == 0 ? null : s;
    }
}
