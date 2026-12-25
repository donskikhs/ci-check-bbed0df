namespace Donskikh.Core.DJ;

/// <summary>Кнопка трека: вид и номер (0…7).</summary>
public readonly record struct CueCell(CueKind Kind, int Slot)
{
    public static readonly IReadOnlyList<CueCell> All =
        [.. new[] { CueKind.Hot, CueKind.Loop }.SelectMany(k => Enumerable.Range(0, CuePoint.SlotCount).Select(s => new CueCell(k, s)))];
}

/// <summary>Почему разметку файла не узнать или не записать. Файл при этом не тронут.</summary>
public sealed class SeratoMarkupException(string message) : IOException(message)
{
    internal static SeratoMarkupException Damaged() => new(Localizer.T("Метки Serato в файле повреждены — файл не изменён."));
    /// <summary>Записать можно только один набор — остальные пропали бы.</summary>
    internal static SeratoMarkupException Ambiguous() => new(Localizer.T("В файле несколько разных наборов меток или тегов — какой верный, не узнать. Файл не изменён."));
}

/// <summary>Метка, как она лежит в файле: запись байт в байт и та же метка во времени плеера.</summary>
public sealed record FileCue(SeratoTags.Entry Entry, CuePoint Raw, CuePoint Cue, double Shift)
{
    /// <summary>Запись та же до байта: у петли есть цвет и закрепление, которых плеер не показывает (Codex §135).</summary>
    public bool SameEntry(FileCue other) => SeratoMarkup.Same(Entry, other.Entry);

    /// <summary>Метка плеера — та же самая: место, имя, цвет.</summary>
    public bool Holds(CuePoint mine) => SamePlace(Cue, mine) && SameLook(Cue, mine);

    /// <summary>Та же, но записана без поправки на шкалу Serato (плеер до 0.19.8).</summary>
    public bool HoldsRaw(CuePoint mine) => SamePlace(Raw, mine) && SameLook(Raw, mine);

    public static bool SamePlace(CuePoint a, CuePoint b) =>
        Math.Abs(a.Start - b.Start) < 0.0015 && a.End == null == (b.End == null) && Math.Abs((a.End ?? 0) - (b.End ?? 0)) < 0.0025;

    public static bool SameLook(CuePoint a, CuePoint b) =>
        (a.Name ?? "") == (b.Name ?? "") && (a.Kind == CueKind.Loop || a.DisplayColor.Equals(b.DisplayColor, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Разметка Serato в файле, прочитанная целиком и без догадок (как <c>SeratoMarkup</c> Mac 1.1.18): «меток нет», «файл не
/// читается» и «разметка повреждена» — разные ответы. По ответу «меток нет» запись стирала бы чужие метки.
/// </summary>
public sealed class SeratoMarkup
{
    /// <summary>В файле есть «Serato Markers2», пусть и без меток. Нет — это не «все метки сняли».</summary>
    public bool IsPresent { get; init; }
    public IReadOnlyList<SeratoTags.Entry> Entries { get; init; } = [];
    public IReadOnlyDictionary<CueCell, FileCue> Cells { get; init; } = new Dictionary<CueCell, FileCue>();
    /// <summary>На сколько время меток в файле больше времени плеера.</summary>
    public double Shift { get; init; }
    /// <summary>Разница шкал самого файла, кто бы ни писал метки. Меняется, если MP3 пересобрали.</summary>
    public double Timeline { get; init; }

    public IReadOnlyList<CuePoint> Cues => [.. Cells.OrderBy(c => c.Key.Kind).ThenBy(c => c.Key.Slot).Select(c => c.Value.Cue)];

    public static bool Same(SeratoTags.Entry a, SeratoTags.Entry b) => a.Name == b.Name && a.Data.AsSpan().SequenceEqual(b.Data);
    public bool SameAs(SeratoMarkup other) => IsPresent == other.IsPresent && SameEntries(Entries, other.Entries);
    private static bool SameEntries(IReadOnlyList<SeratoTags.Entry> a, IReadOnlyList<SeratoTags.Entry> b) => a.Count == b.Count && a.Zip(b).All(p => Same(p.First, p.Second));

    private static CuePoint? CueOf(SeratoTags.Entry entry, long trackId) => SeratoTags.CuesFromEntries([entry], trackId).FirstOrDefault();

    internal static FileCue? FileCueOf(SeratoTags.Entry entry, double shift, long trackId) =>
        CueOf(entry, trackId) is not { } raw ? null
            // До миллисекунды, как в файле: 16,000 с записывается и читается обратно ровно таким же.
            : new FileCue(entry, raw, shift == 0 ? raw : raw with { Start = Math.Max(Math.Round(raw.Start - shift, 3), 0), End = raw.End is { } end ? Math.Round(end - shift, 3) : null }, shift);

    public static SeratoMarkup From(IReadOnlyList<SeratoTags.Entry> entries, double shift, double timeline, long trackId)
    {
        var cells = new Dictionary<CueCell, FileCue>();
        foreach (var entry in entries)
            if (FileCueOf(entry, shift, trackId) is { } cue) cells.TryAdd(new CueCell(cue.Raw.Kind, cue.Raw.Slot), cue);
        return new SeratoMarkup { IsPresent = true, Entries = entries, Cells = cells, Shift = shift, Timeline = timeline };
    }

    /// <summary>Разметка файла. Формат без меток Serato — пустая; не прочитать, повреждена или неоднозначна — исключение.</summary>
    public static SeratoMarkup Load(string path, long trackId = 0)
    {
        try
        {
            RefuseSplitFlac(path);
            using var file = TagLib.File.Create(path);
            var timeline = SeratoTimeline.Shift(path);
            if (file.GetTag(TagLib.TagTypes.Id3v2, false) is TagLib.Id3v2.Tag id3)
            {
                var frames = id3.GetFrames<TagLib.Id3v2.AttachmentFrame>().Where(f => f.Type == TagLib.PictureType.NotAPicture).ToList();
                if (Single([.. frames.Where(f => f.Description == SeratoTags.MarkersDescription).Select(f => Strict(f.Data.Data))]) is { } entries)
                {
                    // До 0.19.8 плеер писал свои метки без поправки; их выдаёт отсутствие кадра Serato и нашей отметки.
                    var serato = frames.Any(f => f.Description is SeratoTimeline.LegacyDescription or SeratoTimeline.MarkDescription);
                    return From(entries, serato ? timeline : 0, timeline, trackId);
                }
            }
            var wrapped = new List<string>();
            if (file.GetTag(TagLib.TagTypes.Xiph, false) is TagLib.Ogg.XiphComment xiph) wrapped.AddRange(xiph.GetField(SeratoTags.MarkersFlacKey));
            if (wrapped.Count == 0 && file.GetTag(TagLib.TagTypes.Apple, false) is TagLib.Mpeg4.AppleTag apple && apple.GetDashBox("com.serato.dj", "markersv2") is { Length: > 0 } box)
                wrapped.Add(box);
            if (Single([.. wrapped.Select(StrictWrapped)]) is { } found) return From(found, 0, 0, trackId);
            return new SeratoMarkup { Timeline = timeline };
        }
        catch (TagLib.UnsupportedFormatException) { return new SeratoMarkup(); } // у такого файла меток Serato не бывает
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException) && Library.Tagging.IsReadFailure(ex))
        {
            throw new IOException(ex.Message, ex);
        }
    }

    /// <summary>
    /// FLAC с двумя блоками комментариев (нестандартный): TagLib видит один, а при записи второй пропадает — и метки, и теги
    /// (Codex §135 P1-2). В такой файл плеер ничего не пишет.
    /// </summary>
    internal static void RefuseSplitFlac(string path)
    {
        if (!Path.GetExtension(path).Equals(".flac", StringComparison.OrdinalIgnoreCase)) return;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var b = new byte[10];
        long at = 0;
        if (stream.ReadAtLeast(b, 10, throwOnEndOfStream: false) == 10 && b.AsSpan(0, 3).SequenceEqual("ID3"u8))
            at = 10 + ((b[6] & 0x7F) << 21 | (b[7] & 0x7F) << 14 | (b[8] & 0x7F) << 7 | (b[9] & 0x7F)) + ((b[5] & 0x10) != 0 ? 10 : 0);
        stream.Position = at;
        if (stream.ReadAtLeast(b.AsSpan(0, 4), 4, throwOnEndOfStream: false) < 4 || !b.AsSpan(0, 4).SequenceEqual("fLaC"u8)) return;
        var comments = 0;
        while (stream.ReadAtLeast(b.AsSpan(0, 4), 4, throwOnEndOfStream: false) == 4)
        {
            if ((b[0] & 0x7F) == 4 && ++comments > 1) throw SeratoMarkupException.Ambiguous();
            if ((b[0] & 0x80) != 0) return;
            stream.Position += b[1] << 16 | b[2] << 8 | b[3];
        }
    }

    /// <summary>Один набор из всех, что нашлись; повторы слово в слово — не потеря.</summary>
    private static List<SeratoTags.Entry>? Single(IReadOnlyList<List<SeratoTags.Entry>> sets)
    {
        if (sets.Count == 0) return null;
        var first = sets[0];
        if (sets.Any(s => !SameEntries(s, first))) throw SeratoMarkupException.Ambiguous();
        var seen = new Dictionary<CueCell, SeratoTags.Entry>();
        foreach (var entry in first)
        {
            if (CueOf(entry, 0) is not { } cue) continue;
            if (!seen.TryAdd(new CueCell(cue.Kind, cue.Slot), entry) && !Same(seen[new CueCell(cue.Kind, cue.Slot)], entry)) throw SeratoMarkupException.Ambiguous();
        }
        return first;
    }

    private static List<SeratoTags.Entry> StrictWrapped(string text)
    {
        var data = SeratoTags.DecodeBase64(text) ?? throw SeratoMarkupException.Damaged();
        return Strict(SeratoTags.UnwrapGeobBody(data) ?? data);
    }

    /// <summary>Обрыв посреди записи — ошибка, а не «дальше меток нет».</summary>
    internal static List<SeratoTags.Entry> Strict(byte[] data)
    {
        if (data.Length < 2 || data[0] != 1 || data[1] != 1) throw SeratoMarkupException.Damaged();
        var end = Array.IndexOf(data, (byte)0, 2);
        var text = System.Text.Encoding.UTF8.GetString(data, 2, (end < 0 ? data.Length : end) - 2);
        if (string.IsNullOrWhiteSpace(text)) return []; // разметка есть, но пустая
        if (SeratoTags.DecodeBase64(text) is not { Length: >= 2 } payload || payload[0] != 1 || payload[1] != 1) throw SeratoMarkupException.Damaged();
        return SeratoTags.EntriesFromPayload(payload, () => throw SeratoMarkupException.Damaged());
    }

    /// <summary>Содержимое кнопок отличается от <paramref name="target"/> (кроме <paramref name="kept"/>) — файл надо переписать.</summary>
    public bool Differs(IReadOnlyDictionary<CueCell, CuePoint> target, IReadOnlySet<CueCell> kept) => CueCell.All.Any(cell =>
        !kept.Contains(cell) && (Cells.GetValueOrDefault(cell), target.GetValueOrDefault(cell)) switch
        {
            (null, null) => false,
            ({ } file, { } cue) => !file.Holds(cue),
            _ => true,
        });

    /// <summary>
    /// Разметка с метками <paramref name="target"/>. Неизменившиеся метки, <paramref name="kept"/> и всё незнакомое переносится
    /// байт в байт; у поправленной петли цвет и закрепление остаются. Время — в шкале Serato этого файла.
    /// </summary>
    public SeratoMarkup With(IReadOnlyDictionary<CueCell, CuePoint> target, IReadOnlySet<CueCell> kept, long trackId)
    {
        var move = (long)Math.Round((Timeline - Shift) * 1000, MidpointRounding.AwayFromZero);
        var others = Entries.Where(e => e.Name is not ("CUE" or "LOOP")).ToList();
        var result = others.Where(e => e.Name == "COLOR").ToList();
        if (result.Count == 0) result.Add(new SeratoTags.Entry("COLOR", [0, 0xFF, 0xFF, 0xFF]));
        foreach (var cell in CueCell.All)
        {
            var file = Cells.GetValueOrDefault(cell);
            var cue = target.GetValueOrDefault(cell);
            if (file != null && (kept.Contains(cell) || (cue != null && file.Holds(cue)))) { result.Add(Moved(file.Entry, move)); continue; }
            if (cue == null) continue;
            var entry = SeratoTags.EntryOf(cue with { Start = cue.Start + Timeline, End = cue.End + Timeline });
            if (entry == null) continue;
            if (file != null && cell.Kind == CueKind.Loop && file.Entry.Data.Length >= 20) file.Entry.Data.AsSpan(10, 10).CopyTo(entry.Data.AsSpan(10));
            result.Add(entry);
        }
        result.AddRange(Entries.Where(e => e.Name is "CUE" or "LOOP" && CueOf(e, 0) == null).Select(e => Moved(e, move)));
        result.AddRange(others.Where(e => e.Name != "COLOR"));
        return From(result, Timeline, Timeline, trackId);
    }

    private static SeratoTags.Entry Moved(SeratoTags.Entry entry, long ms)
    {
        if (ms == 0) return entry;
        var data = (byte[])entry.Data.Clone();
        foreach (var at in entry.Name == "LOOP" ? new[] { 2, 6 } : [2])
        {
            if (at + 4 > data.Length) continue;
            var span = data.AsSpan(at, 4);
            var value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(span);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(span, (uint)Math.Clamp(value + ms, 0, uint.MaxValue));
        }
        return new SeratoTags.Entry(entry.Name, data);
    }

    /// <summary>Записать в файл вместо этой разметки. В файле уже другая — <see cref="Tags.FileChangedException"/>: сверить заново.</summary>
    /// <returns>Версия файла после записи.</returns>
    public Tags.FileStamp Replace(string path, SeratoMarkup written)
    {
        if (!SeratoTags.CanWrite(path)) throw new NotSupportedException($"Метки Serato в «{Path.GetExtension(path)}» не записываются");
        return Tags.SafeRewrite.Run(path, temp =>
        {
            var now = Load(temp);
            if (!now.SameAs(this) || Math.Abs(now.Timeline - Timeline) > 0.0005 || Math.Abs(now.Shift - Shift) > 0.0005) throw new Tags.FileChangedException();
            SeratoTags.WriteEntries(temp, written.Entries);
        }).Result;
    }
}

/// <summary>
/// Спор о метках трека: какими спорные кнопки были в плеере и в файле, когда человека спросили. Ответ действует, только пока обе
/// стороны те же (Codex §133): иначе «оставить метки плеера» стёрло бы правку, которой он не видел.
/// </summary>
public sealed class CueDispute
{
    public sealed record Versions(CuePoint? Player, SeratoTags.Entry? File, CuePoint? FileCue, bool IsBeyondEnd);

    public Dictionary<CueCell, Versions> Cells { get; } = [];
    public double Timeline { get; init; }

    internal bool Covers(CueCell cell, Versions now, SeratoMarkup markup) =>
        Math.Abs(Timeline - markup.Timeline) < 0.0005 && Cells.TryGetValue(cell, out var was) && was.IsBeyondEnd == now.IsBeyondEnd
        && was.File == null == (now.File == null) && (was.File == null || SeratoMarkup.Same(was.File, now.File!)) && Content(was.Player) == Content(now.Player);

    private static (double, double?, string?, string?)? Content(CuePoint? c) => c == null ? null : (c.Start, c.End, c.Name, c.Color);
}

/// <summary>Ответ на спор; без ответа спорные кнопки не трогаются ни в файле, ни в плеере.</summary>
public sealed record CueAnswer(CueDispute Dispute, bool KeepPlayer);

/// <summary>Итог сверки меток трека с файлом.</summary>
public sealed class CueMerge
{
    /// <summary>Метки медиатеки после сверки.</summary>
    public IReadOnlyList<CuePoint> Cues { get; internal set; } = [];
    /// <summary>Сколько кнопок сверка поменяла в медиатеке.</summary>
    public int Changed { get; set; }
    /// <summary>Метки файла, которых плеер не показывает, но и не стирает (за концом трека; удаления никто не видел).</summary>
    public HashSet<CueCell> Kept { get; } = [];
    /// <summary>Метки файла на кнопках, пустых в плеере: занимать эти кнопки нельзя.</summary>
    public List<CuePoint> Reserved { get; } = [];
    /// <summary>Изменилось и в файле, и в плеере по-разному. Есть спор — файл не пишется.</summary>
    public CueDispute? Dispute { get; internal set; }

    public Dictionary<CueCell, CuePoint> Target => Cues.ToDictionary(c => new CueCell(c.Kind, c.Slot));
}
