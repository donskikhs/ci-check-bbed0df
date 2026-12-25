using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.Library;
using Donskikh.Core.Models;
using Donskikh.Core.Tags;
using Xunit;

namespace Donskikh.App.Tests;

/// <summary>0.19.8: метка, поставленная или изменённая в Serato, не стирается записью плеера (Mac 1.1.18, Codex §131, §133, §135).</summary>
public sealed class SeratoMergeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-merge-").FullName;
    private readonly string _path;
    private readonly LibraryService _library;
    private int _step;

    public SeratoMergeTests()
    {
        _path = Path.Combine(_dir, "a.mp3");
        File.Copy(Fixture("tone.mp3"), _path);
        _library = new LibraryService(Path.Combine(_dir, "l.sqlite"));
    }

    public void Dispose()
    {
        _library.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
    private static CuePoint Hot(int slot, double start, string? name = null, string? color = null) =>
        new() { Kind = CueKind.Hot, Slot = slot, Start = start, Name = name, Color = color };
    private static CuePoint Loop(int slot, double start, double end) => new() { Kind = CueKind.Loop, Slot = slot, Start = start, End = end };

    private async Task<Track> AddAsync(params CuePoint[] inFile)
    {
        if (inFile.Length > 0) SeratoTags.WriteCues(_path, inFile);
        var track = await RowAsync();
        await SeratoCueSync.ImportAsync(_library, track, required: true);
        return track;
    }

    private async Task<Track> RowAsync() => (await _library.Run(r =>
    {
        r.UpsertTrack(MetadataReader.Read(_path, null, 1) with { Duration = 130 });
        return r.TrackById(r.TrackIdByPath(_path)!.Value);
    }))!;

    private Task Save(Track t, CuePoint cue) => _library.Run(r => r.SaveCue(cue with { TrackId = t.Id }, 130, writeTags: true));
    private Task Delete(Track t, CueKind kind, int slot) => _library.Run(r => r.DeleteCue(t.Id, kind, slot, writeTags: true));
    private async Task<string> Library(Track t) => Text(await _library.Run(r => r.Cues(t.Id)));
    private string InFile() => Text(SeratoTags.ReadCues(_path, 0, strict: true));
    private static string Text(IEnumerable<CuePoint> cues) => string.Join(" ", cues.OrderBy(c => c.Kind).ThenBy(c => c.Slot)
        .Select(c => FormattableString.Invariant($"{(c.Kind == CueKind.Loop ? "L" : "")}{c.Slot}@{c.Start:0.##}{c.Name}")));

    /// <summary>Так файл правит Serato: записи меняются поштучно, остальные байты прежние.</summary>
    private void Outside(Func<List<SeratoTags.Entry>, IEnumerable<SeratoTags.Entry>> change)
    {
        SeratoTags.WriteEntries(_path, change([.. SeratoMarkup.Load(_path).Entries]).ToList());
        File.SetLastWriteTimeUtc(_path, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(1234.5 + 7000 * ++_step));
    }

    private void OutsideSet(params CuePoint[] cues)
    {
        var shift = SeratoMarkup.Load(_path) is { IsPresent: true } m ? m.Shift : SeratoTimeline.Shift(_path);
        Outside(all => all.Where(e => e.Name == "COLOR").Concat(cues.Select(c => SeratoTags.EntryOf(c with { Start = c.Start + shift, End = c.End + shift })!)));
    }

    [Fact]
    public async Task OneSidedChangesGoTheOtherWay()
    {
        var t = await AddAsync(Hot(0, 10, "a"), Hot(1, 20, "b"), Hot(2, 30, "c"), Hot(3, 40, "d"));
        await Save(t, Hot(0, 11, "a"));                 // подвинули в плеере
        await Delete(t, CueKind.Hot, 1);                // сняли в плеере
        OutsideSet(Hot(0, 10, "a"), Hot(1, 20, "b"), Hot(2, 33, "c"), Hot(5, 50, "e")); // Serato: подвинута 2, снята 3, новая 5
        var merge = await SeratoCueSync.WriteAsync(_library, t);
        Assert.Null(merge!.Dispute);
        Assert.Equal("0@11a 2@33c 5@50e", InFile());
        Assert.Equal(InFile(), await Library(t));
        Assert.False(await _library.Run(r => r.AreTagsBehind(t.Id)));
    }

    /// <summary>Главная потеря до 0.19.8: кнопку заняли и там, и там — запись плеера стирала метку Serato.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothSidesChangedAsksAndAnswerWorks(bool keepPlayer)
    {
        var t = await AddAsync(Hot(0, 10));
        await Save(t, Hot(1, 20, "мой"));
        OutsideSet(Hot(0, 10), Hot(1, 25, "S"), Hot(2, 60, "new"));
        var before = File.ReadAllBytes(_path);
        var merge = await SeratoCueSync.WriteAsync(_library, t);
        Assert.Equal([new CueCell(CueKind.Hot, 1)], merge!.Dispute!.Cells.Keys);
        Assert.Equal(before, File.ReadAllBytes(_path));
        Assert.True(await _library.Run(r => r.AreTagsBehind(t.Id)));
        // Перезапуск и повторное открытие трека: спор не забыт.
        Assert.NotNull((await SeratoCueSync.ImportAsync(_library, t))!.Dispute);

        Assert.Null((await SeratoCueSync.ResolveAsync(_library, t, new CueAnswer(merge.Dispute, keepPlayer), write: true))!.Dispute);
        Assert.Equal(keepPlayer ? "0@10 1@20мой 2@60new" : "0@10 1@25S 2@60new", InFile());
        Assert.Equal(InFile(), await Library(t));
        Assert.Null(await SeratoCueSync.ImportAsync(_library, t));
    }

    /// <summary>Пока человек думал, метку в Serato снова подвинули: ответ на прежний вопрос её не стирает.</summary>
    [Fact]
    public async Task StaleAnswerDoesNotOverwrite()
    {
        var t = await AddAsync(Hot(0, 10));
        await Save(t, Hot(0, 12));
        OutsideSet(Hot(0, 14));
        var dispute = (await SeratoCueSync.WriteAsync(_library, t))!.Dispute!;
        OutsideSet(Hot(0, 16));
        var again = await SeratoCueSync.ResolveAsync(_library, t, new CueAnswer(dispute, KeepPlayer: true), write: true);
        Assert.NotNull(again!.Dispute);
        Assert.Equal("0@16", InFile());
        Assert.Equal("0@12", await Library(t));
    }

    [Fact]
    public async Task AnswerWithoutWritingLeavesFileAlone()
    {
        var t = await AddAsync(Hot(0, 10));
        await _library.Run(r => r.SaveCue(Hot(0, 12) with { TrackId = t.Id }, 130));
        OutsideSet(Hot(0, 14));
        var dispute = (await SeratoCueSync.ImportAsync(_library, t))!.Dispute!;
        var before = File.ReadAllBytes(_path);
        Assert.Null((await SeratoCueSync.ResolveAsync(_library, t, new CueAnswer(dispute, KeepPlayer: true), write: false))!.Dispute);
        Assert.Equal(before, File.ReadAllBytes(_path));
        Assert.Equal("0@12", await Library(t));
        Assert.Null(await SeratoCueSync.ImportAsync(_library, t));
    }

    /// <summary>§135: петлю сняли в плеере, а в Serato её закрепили или перекрасили — молча не удаляется.</summary>
    [Theory]
    [InlineData(19)] // закреплена
    [InlineData(16)] // цвет
    public async Task LoopRemovedHereButRestyledInSeratoAsks(int at)
    {
        var t = await AddAsync(Hot(0, 10), Loop(1, 20, 24));
        await Delete(t, CueKind.Loop, 1);
        Outside(all => { all.First(e => e.Name == "LOOP").Data[at] ^= 1; return all; });
        var merge = await SeratoCueSync.WriteAsync(_library, t);
        Assert.Equal([new CueCell(CueKind.Loop, 1)], merge!.Dispute!.Cells.Keys);
        Assert.Equal("0@10 L1@20", InFile());
    }

    /// <summary>Петля осталась: чужие цвет и закрепление переживают и соседнюю правку, и правку самой петли.</summary>
    [Fact]
    public async Task LoopStyleAndUnknownEntriesSurvive()
    {
        var t = await AddAsync(Hot(0, 10), Loop(1, 20, 24));
        Outside(all => { all.First(e => e.Name == "LOOP").Data[19] = 1; return all.Append(new SeratoTags.Entry("BPMLOCK", [1])); });
        await Save(t, Hot(2, 30));
        await SeratoCueSync.WriteAsync(_library, t);
        await Save(t, Loop(1, 21, 25));
        Assert.Null((await SeratoCueSync.WriteAsync(_library, t))!.Dispute);
        var now = SeratoMarkup.Load(_path);
        Assert.Equal("0@10 2@30 L1@21", InFile());
        Assert.Equal(1, now.Cells[new CueCell(CueKind.Loop, 1)].Entry.Data[19]);
        Assert.Contains(now.Entries, e => e.Name == "BPMLOCK");
    }

    [Fact]
    public async Task StrippedTagsKeepLibraryAndEmptiedMarkupAsks()
    {
        var t = await AddAsync(Hot(0, 10), Hot(1, 20));
        OutsideSet();
        Assert.Equal(2, (await SeratoCueSync.ImportAsync(_library, t))!.Dispute!.Cells.Count);
        File.Copy(Fixture("tone.mp3"), _path, overwrite: true); // файл перекачали
        Assert.Null((await SeratoCueSync.ImportAsync(_library, t, required: true))!.Dispute);
        Assert.Equal("0@10 1@20", await Library(t));
    }

    [Fact]
    public async Task DamagedOrDoubleMarkupIsNeverOverwritten()
    {
        var t = await AddAsync(Hot(0, 10));
        await Save(t, Hot(1, 20));
        void Frames(params byte[][] sets)
        {
            using var file = TagLib.File.Create(_path);
            var id3 = (TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2, true);
            foreach (var f in id3.GetFrames<TagLib.Id3v2.AttachmentFrame>().Where(f => f.Description == SeratoTags.MarkersDescription).ToList()) id3.RemoveFrame(f);
            // AddFrame не заменяет: в файле окажутся оба.
            foreach (var data in sets)
                id3.AddFrame(new TagLib.Id3v2.AttachmentFrame { Type = TagLib.PictureType.NotAPicture, MimeType = SeratoTags.MimeType, Description = SeratoTags.MarkersDescription, Filename = "", Data = data, TextEncoding = TagLib.StringType.Latin1 });
            file.Save();
        }
        var whole = SeratoTags.GeobData([Hot(0, 10), Hot(4, 44)]);
        var payload = SeratoTags.Payload([Hot(0, 10), Hot(4, 44)]);
        byte[] broken = [1, 1, .. System.Text.Encoding.ASCII.GetBytes(SeratoTags.EncodeBase64(payload[..^9])), 0];
        foreach (var sets in new[] { [broken], new[] { whole, SeratoTags.GeobData([Hot(0, 77)]) } })
        {
            Frames(sets);
            var before = File.ReadAllBytes(_path);
            await Assert.ThrowsAsync<SeratoMarkupException>(() => SeratoCueSync.WriteAsync(_library, t));
            Assert.Equal(before, File.ReadAllBytes(_path));
            Assert.Equal("0@10 1@20", await Library(t));
        }
        Frames(whole, whole); // повтор слово в слово — не потеря
        await SeratoCueSync.WriteAsync(_library, t);
        Assert.Equal("0@9.96 1@20 4@43.96", InFile()); // набор записан «как есть», а отметка шкалы в файле уже стоит
    }

    /// <summary>Два блока комментариев FLAC: TagLib видит один, второй при записи пропал бы — отказ и для меток, и для тегов.</summary>
    [Fact]
    public void FlacWithTwoCommentBlocksIsRefused()
    {
        var path = Path.Combine(_dir, "b.flac");
        File.Copy(Fixture("tone.flac"), path);
        SeratoTags.WriteCues(path, [Hot(1, 0.2, "First")]);
        Assert.Equal("1@0.2First", Text(SeratoTags.ReadCues(path, 0, strict: true)));
        var b = File.ReadAllBytes(path);
        var info = 4 + 4 + (b[5] << 16 | b[6] << 8 | b[7]);
        byte[] second = [4, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0]; // пустой блок VORBIS_COMMENT
        File.WriteAllBytes(path, [.. b[..info], .. second, .. b[info..]]);
        var before = File.ReadAllBytes(path);
        Assert.Throws<SeratoMarkupException>(() => SeratoTags.WriteCues(path, [Hot(3, 0.3)]));
        var edit = new TagEdit();
        edit.Values[TagField.Title] = "X";
        Assert.Throws<SeratoMarkupException>(() => TagWriter.Write(path, edit));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    // ── Медиатека прежних версий и шкала Serato ──────────────────────────────

    /// <summary>Файл Serato (есть «Serato Markers_») от LAME: его время на 39 мс больше; прочитанное прежней версией поправляется.</summary>
    [Fact]
    public async Task OldLibraryIsCorrectedToSeratoTimeline()
    {
        File.Copy(Fixture("clicks/lame44100.mp3"), _path, overwrite: true);
        SeratoTags.WriteEntries(_path, [SeratoTags.EntryOf(Hot(0, 10.039, "S"))!, SeratoTags.EntryOf(Hot(1, 20.039, "S"))!, SeratoTags.EntryOf(Hot(2, 30, "S"))!]);
        var t = await RowAsync();
        var shift = SeratoTimeline.Shift(_path);
        Assert.InRange(shift, 0.0391, 0.0393);
        await _library.Run(r =>
        {
            r.ImportCues([Hot(0, 10.039, "S") with { Origin = CueOrigin.Serato }], t.Id, 130);
            r.SaveCue(Hot(1, 20.039, "S") with { TrackId = t.Id }, 130); // стояла в плеере: место верное, запись — без поправки
        });
        var merge = await SeratoCueSync.WriteAsync(_library, t);
        Assert.Null(merge!.Dispute);
        var cues = await _library.Run(r => r.Cues(t.Id));
        Assert.Equal(10.039 - shift, cues[0].Start, 0.0006);
        Assert.Equal(20.039, cues[1].Start, 4);
        Assert.Equal(30 - shift, cues[2].Start, 0.0006);
        var raw = SeratoMarkup.Load(_path).Cells.Values.Select(c => c.Raw.Start).Order().ToList();
        Assert.Equal([10.039, 20.078, 30], raw);
        // Дальше ничего не «уезжает».
        for (var i = 0; i < 5; i++) { await Save(t, Hot(5, 50 + i)); await SeratoCueSync.WriteAsync(_library, t); }
        Assert.Equal(cues.Select(c => c.Start), (await _library.Run(r => r.Cues(t.Id))).Take(3).Select(c => c.Start));
        Assert.Equal(raw, SeratoMarkup.Load(_path).Cells.Values.Select(c => c.Raw.Start).Order().Take(2).Append(30).Order());
    }

    /// <summary>Файл без кадра Serato — метки в нём писал плеер, время верно как есть.</summary>
    [Fact]
    public async Task OldPlayerFileKeepsPlaces()
    {
        File.Copy(Fixture("clicks/lame44100.mp3"), _path, overwrite: true);
        SeratoTags.WriteEntries(_path, [SeratoTags.EntryOf(Hot(0, 10))!]);
        using (var file = TagLib.File.Create(_path))
        {
            var id3 = (TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2, true);
            id3.RemoveFrame(id3.GetFrames<TagLib.Id3v2.AttachmentFrame>().Single(f => f.Description == SeratoTimeline.MarkDescription));
            file.Save();
        }
        var t = await RowAsync();
        await SeratoCueSync.ImportAsync(_library, t);
        Assert.Equal(10, (await _library.Run(r => r.Cues(t.Id)))[0].Start, 4);
    }

    /// <summary>Без снимка (медиатека 0.19.7) разные метки на одной кнопке — вопрос, а не победа медиатеки.</summary>
    [Fact]
    public async Task OldLibraryWithDifferentCueAsks()
    {
        SeratoTags.WriteCues(_path, [Hot(0, 14, "S")]);
        var t = await RowAsync();
        await Save(t, Hot(0, 10, "мой"));
        Assert.NotNull((await SeratoCueSync.WriteAsync(_library, t))!.Dispute);
        Assert.Equal("0@14S", InFile());
        Assert.Equal("0@10мой", await Library(t));
        Assert.Contains("0:14.00 «S»", CuePadsPanel.Describe((await SeratoCueSync.WriteAsync(_library, t))!.Dispute!));
    }

    [Fact]
    public async Task ColorOnlyDifferenceIsVisibleInQuestion()
    {
        SeratoTags.WriteCues(_path, [Hot(0, 14, "S", "00FF00")]);
        var t = await RowAsync();
        await Save(t, Hot(0, 14, "S", "FF0000"));
        var text = CuePadsPanel.Describe((await SeratoCueSync.WriteAsync(_library, t))!.Dispute!);
        Assert.Contains("FF0000", text);
        Assert.Contains("00FF00", text);
    }

    [Fact]
    public async Task AutoCuesReportDisputeAndLeaveReservedPads()
    {
        var t = await AddAsync(Hot(0, 50), Hot(6, 200)); // 6 — за концом трека
        await _library.Run(r => r.SaveAnalysis(t.Id, new AnalysisValues(120, "Am", 0, 0, 128, -9, 0.9, 120,
            new(120, 0, 0.9, 0, 16, 112, null, 6, Enumerable.Repeat((byte)8, 64).ToArray(), Enumerable.Repeat((byte)9, 64).ToArray()))));
        await Save(t, Hot(1, 20));
        OutsideSet(Hot(0, 50), Hot(1, 25), Hot(6, 200));
        var report = await AutoCuePlacer.PlaceAsync(_library, [t.Id], writeTags: true);
        Assert.Equal(1, report.Disputed);
        Assert.Equal("0@50 1@25 6@200", InFile());
        Assert.DoesNotContain(await _library.Run(r => r.Cues(t.Id)), c => c.Slot == 6);
    }

    /// <summary>Ревью 0.19.8, P1: на месте метки, снятой или подвинутой в плеере, в Serato поставили свою — она не стирается.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeratoCueOnPlaceOfRemovedPlayerCueIsNotErased(bool moved)
    {
        var t = await AddAsync(Hot(0, 10));
        await _library.Run(r => r.SaveCue(Hot(1, 30) with { TrackId = t.Id }, 130));
        if (moved) await _library.Run(r => r.SaveCue(Hot(1, 31) with { TrackId = t.Id }, 130));
        else await _library.Run(r => r.DeleteCue(t.Id, CueKind.Hot, 1));
        OutsideSet(Hot(0, 10), Hot(1, 30, "Serato"));
        await Save(t, Hot(2, 50));
        var merge = await SeratoCueSync.WriteAsync(_library, t);
        Assert.Equal([new CueCell(CueKind.Hot, 1)], merge!.Dispute!.Cells.Keys);
        Assert.Equal("0@10 1@30Serato", InFile());
        await SeratoCueSync.ResolveAsync(_library, t, new CueAnswer(merge.Dispute, KeepPlayer: false), write: true);
        Assert.Equal("0@10 1@30Serato 2@50", InFile());
    }

    /// <summary>Окно «Границы и метки» открыто, а метки тем временем пришли из Serato: нетронутое в окне не затирается.</summary>
    [Fact]
    public async Task OpenBoundsWindowDoesNotUndoSerato()
    {
        var t = await AddAsync(Hot(0, 10), Hot(1, 20), Hot(2, 30));
        var known = await _library.Run(r => r.Cues(t.Id));
        OutsideSet(Hot(0, 15), Hot(2, 35));
        await SeratoCueSync.ImportAsync(_library, t);
        // В окне подвинули только третью (её подвинули и в Serato).
        await _library.Run(r => r.SaveBoundsAndHotCues(t.Id, 1, null, [known[0], known[1], known[2] with { Start = 33 }], 130, known: known, writeTags: true));
        Assert.Equal("0@15 2@33", await Library(t));
        var merge = await SeratoCueSync.WriteAsync(_library, t);
        Assert.Equal([new CueCell(CueKind.Hot, 2)], merge!.Dispute!.Cells.Keys);
        Assert.Equal("0@15 2@35", InFile());
    }

    /// <summary>Метка Serato из прежней версии, переименованная в плеере: ответ «из плеера» оставляет её на месте Serato.</summary>
    [Fact]
    public async Task RenamedOldSeratoCueKeepsSeratoPlace()
    {
        File.Copy(Fixture("clicks/lame44100.mp3"), _path, overwrite: true);
        SeratoTags.WriteEntries(_path, [SeratoTags.EntryOf(Hot(0, 10.039, "S"))!]);
        var t = await RowAsync();
        await _library.Run(r => r.ImportCues([Hot(0, 10.039, "мой") with { Origin = CueOrigin.Serato }], t.Id, 130));
        var dispute = (await SeratoCueSync.WriteAsync(_library, t))!.Dispute!;
        Assert.Null((await SeratoCueSync.ResolveAsync(_library, t, new CueAnswer(dispute, KeepPlayer: true), write: true))!.Dispute);
        var now = SeratoMarkup.Load(_path).Cells.Values.Single();
        Assert.Equal((10.039, "мой"), (now.Raw.Start, now.Raw.Name));
    }

    /// <summary>Первая доля раньше поправки — сетка сдвигается на целый такт, «раз» остаётся сильной долей.</summary>
    [Fact]
    public void EarlyGridMovesByWholeBar()
    {
        File.Copy(Fixture("clicks/lame44100.mp3"), _path, overwrite: true);
        using (var file = TagLib.File.Create(_path))
        {
            ((TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2, true)).AddFrame(new TagLib.Id3v2.AttachmentFrame
            {
                Type = TagLib.PictureType.NotAPicture, MimeType = SeratoTags.MimeType, Description = SeratoTags.BeatGridDescription, Filename = "",
                Data = SeratoTags.EncodeBeatGrid(new SeratoTags.Grid(0.02, 120)), TextEncoding = TagLib.StringType.Latin1,
            });
            file.Save();
        }
        using var again = TagLib.File.Create(_path);
        Assert.Equal(0.02 - 1728 / 44100.0 + 2, SeratoTags.ReadBeatGrid(again)!.Value.FirstBeat, 4);
    }

    /// <summary>Экспорт сообщает панели звучащего трека, что пришло из файла.</summary>
    [Fact]
    public async Task ExportTellsLoadedTrack()
    {
        var t = await AddAsync(Hot(0, 10));
        OutsideSet(Hot(0, 15));
        var told = new List<(long, int)>();
        var snapshot = await _library.Run(r => DJLibrarySnapshot.Make(r, includeWholeLibrary: true));
        await MainWindow.WriteSeratoCuesAsync(_library, snapshot, (id, merge) => { told.Add((id, merge!.Changed)); return Task.CompletedTask; });
        Assert.Equal([(t.Id, 1)], told);
    }

    [Fact]
    public async Task GridsReadBeforeAreRereadOnce()
    {
        File.Copy(Fixture("clicks/lame44100.mp3"), _path, overwrite: true);
        using (var file = TagLib.File.Create(_path))
        {
            ((TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2, true)).AddFrame(new TagLib.Id3v2.AttachmentFrame
            {
                Type = TagLib.PictureType.NotAPicture, MimeType = SeratoTags.MimeType, Description = SeratoTags.BeatGridDescription, Filename = "",
                Data = SeratoTags.EncodeBeatGrid(new SeratoTags.Grid(0.5, 120)), TextEncoding = TagLib.StringType.Latin1,
            });
            file.Save();
        }
        await _library.Run(r => r.UpsertTrack(MetadataReader.Read(_path, null, 1) with { SeratoFirstBeat = 0.5, SeratoBpm = 120 }));
        await MainWindow.RereadSeratoGridsAsync(_library);
        var t = (await _library.Run(r => r.TrackById(r.TrackIdByPath(_path)!.Value)))!;
        Assert.Equal(0.5 - 1728 / 44100.0, t.SeratoFirstBeat!.Value, 4);
        Assert.Empty(await _library.Run(r => r.SeratoGridsToReread()));
    }
}
