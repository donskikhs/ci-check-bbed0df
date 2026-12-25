using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.Library;
using Donskikh.Core.Tags;

namespace Donskikh.Core.Tests;

/// <summary>Аудит Codex 0.19.5, №4–5: какая версия файла прочитана и что из неё в медиатеку не возвращается.</summary>
public sealed class CueStampTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-cuestamp-").FullName;
    private readonly LibraryDatabase _db;
    private readonly LibraryRepository _repo;
    private readonly long _id;
    private static readonly DateTime When = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc).AddTicks(1234567);

    public CueStampTests()
    {
        _db = new LibraryDatabase(Path.Combine(_dir, "l.sqlite"));
        _repo = new LibraryRepository(_db);
        _repo.UpsertTrack(new Models.Track { FilePath = "/m/a.mp3", Title = "A", Format = "MP3", Duration = 100, DateAdded = 1 });
        _id = _repo.TrackIdByPath("/m/a.mp3")!.Value;
    }

    public void Dispose() { _db.Dispose(); Directory.Delete(_dir, true); }

    private static CuePoint Serato(int slot, double start) => new() { Kind = CueKind.Hot, Slot = slot, Start = start, Origin = CueOrigin.Serato };
    private int ImportFileCues(long id, IReadOnlyList<CuePoint> file, FileStamp version, double duration) =>
        _repo.MergeFileCues(id, SeratoMarkup.From([.. file.Select(c => SeratoTags.EntryOf(c)!)], 0, 0, id), version, duration).Changed;
    private double[] Starts() => [.. _repo.Cues(_id).Select(c => c.Start)];

    [Fact]
    public void ChangeWithinHalfSecondIsAnotherFile()
    {
        _repo.MarkSeratoImported(_id, When);
        Assert.False(_repo.NeedsSeratoImport(_id, When)); // существующая медиатека не перечитывается
        Assert.True(_repo.NeedsSeratoImport(_id, When.AddMilliseconds(10)));
        Assert.True(_repo.NeedsSeratoImport(_id, When.AddMilliseconds(400)));
    }

    /// <summary>FAT: время кратно секундам и «только что» — повторное чтение нужно; размер другой — тоже.</summary>
    [Fact]
    public void CoarseTimeIsNotTrusted()
    {
        var now = DateTime.UtcNow;
        var fat = new FileStamp(10, new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc));
        ImportFileCues(_id, [], fat, 100);
        Assert.True(_repo.NeedsSeratoImport(_id, fat));
        var old = new FileStamp(10, fat.ModifiedUtc.AddMinutes(-1));
        ImportFileCues(_id, [], old, 100);
        Assert.False(_repo.NeedsSeratoImport(_id, old));
        Assert.True(_repo.NeedsSeratoImport(_id, old with { Size = 11 }));
        Assert.False(new FileStamp(1, When).MayHideChange(When));
    }

    /// <summary>Файл читала прежняя версия программы: чего в медиатеке нет — убрали до обновления, назад не вернётся.</summary>
    [Fact]
    public void CuesRemovedBeforeUpgradeStayRemoved()
    {
        _repo.SaveCue(new CuePoint { TrackId = _id, Kind = CueKind.Hot, Slot = 0, Start = 5 }, 100);
        _repo.MarkSeratoImported(_id, When);
        Assert.False(_repo.HasFileRow(_id));
        CuePoint[] file = [Serato(0, 5), Serato(1, 20)];
        Assert.Equal(0, ImportFileCues(_id, file, new FileStamp(10, When), 100));
        Assert.True(_repo.HasFileRow(_id));
        Assert.Equal(1, ImportFileCues(_id, [.. file, Serato(2, 30)], new FileStamp(12, When.AddMinutes(1)), 100));
        Assert.Equal([5, 30], Starts());
        // Из файла её убрали — запись снята; поставили снова — это уже новая метка.
        ImportFileCues(_id, [Serato(0, 5)], new FileStamp(10, When.AddMinutes(2)), 100);
        Assert.Empty(_repo.RemovedCues(_id));
        Assert.Equal(1, ImportFileCues(_id, file, new FileStamp(12, When.AddMinutes(3)), 100));
    }

    [Fact]
    public void EveryRemovalIsRememberedAndRestoringForgets()
    {
        ImportFileCues(_id, [Serato(0, 5), Serato(1, 20), new CuePoint { Kind = CueKind.Loop, Slot = 0, Start = 1, End = 2, Origin = CueOrigin.Serato }], new FileStamp(1, When), 100);
        _repo.DeleteCue(_id, CueKind.Loop, 0);
        _repo.SaveBoundsAndHotCues(_id, null, null, [new CuePoint { Kind = CueKind.Hot, Slot = 1, Start = 21 }], 100);
        Assert.Equal(3, _repo.RemovedCues(_id).Count);
        Assert.Equal(0, _repo.ImportCues([Serato(0, 5.0004), new CuePoint { Kind = CueKind.Loop, Slot = 0, Start = 1, End = 2, Origin = CueOrigin.Serato }], _id, 100));
        _repo.SaveCue(new CuePoint { TrackId = _id, Kind = CueKind.Hot, Slot = 0, Start = 5 }, 100);
        Assert.Equal([(CueKind.Loop, 0), (CueKind.Hot, 1)], _repo.RemovedCues(_id).Select(c => (c.Kind, c.Slot)).OrderByDescending(c => c.Kind));
        Assert.False(_repo.AreTagsBehind(_id));
    }

    /// <summary>Внешняя правка тега между копией и заменой не пропадает: правка плеера делается заново с новой версии.</summary>
    [Fact]
    public void OutsideTagChangeIsMerged()
    {
        var path = Path.Combine(_dir, "a.mp3");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), path);
        var calls = 0;
        SafeRewrite.BeforeReplace.Value = p =>
        {
            if (++calls > 1) return;
            using var f = TagLib.File.Create(p);
            f.Tag.Comment = "чужая правка";
            f.Save();
        };
        try
        {
            var edit = new TagEdit();
            edit.Values[TagField.Genre] = "House";
            var written = TagWriter.Write(path, edit)!.Value;
            Assert.Equal(FileStamp.Read(path), written.Result);
        }
        finally { SafeRewrite.BeforeReplace.Value = null; }
        Assert.Equal(2, calls);
        using var file = TagLib.File.Create(path);
        Assert.Equal(("чужая правка", "House"), (file.Tag.Comment, file.Tag.FirstGenre));
    }
}
