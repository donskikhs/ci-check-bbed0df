using Donskikh.Core.Database;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;
using Section = Donskikh.Core.Mixing.TrackSections.Section;
using Kind = Donskikh.Core.Mixing.TrackSections.Kind;

namespace Donskikh.Core.Tests;

/// <summary>Части трека и их ручная правка (перенос Mac 1.1.14): операции, хранение в mix_structure, сохранение при новом анализе.</summary>
public sealed class TrackSectionsTests
{
    // 120 BPM: такт 2 с, 64 такта = 128 с; вступление до 16 с, концовка с 112 с.
    private static MixStructure S(double intro = 16, double fade = 112, double? drop = null) =>
        new(120, 0, 0.9, 0, intro, fade, drop, 6, Enumerable.Repeat((byte)8, 64).ToArray(), Enumerable.Repeat((byte)9, 64).ToArray());

    private static readonly Section[] Edited =
    [
        new(Kind.Intro, 0, 20), new(Kind.Main, 20, 40), new(Kind.Drop, 40, 56), new(Kind.Main, 56, 110), new(Kind.Outro, 110, 128),
    ];

    [Fact]
    public void ManualSectionsSetMixMarksAndSurviveEncoding()
    {
        var analyzed = TrackSections.Sections(S(), 0, 128)!;
        var edited = S().WithSections(Edited, analyzed, 0, 128);
        Assert.Equal(20, edited.IntroEnd);
        Assert.Equal(110, edited.FadeStart);
        Assert.Equal(40, edited.DropAt);
        Assert.Equal(new MixStructure.Marks(16, 112, null), edited.Analyzed);
        Assert.True(edited.IsEdited);
        var decoded = MixStructure.Parse(edited.Encoded)!;
        Assert.Equal(edited, decoded);
        Assert.Equal(Edited, decoded.Manual);
        Assert.Equal(Edited, TrackSections.Sections(decoded, 0, 128));
        // «Как нашёл анализ»: прежние границы, правки нет, строка — как без правки.
        var reset = decoded.ResettingEdits();
        Assert.False(reset.IsEdited);
        Assert.Equal(16, reset.IntroEnd);
        Assert.Equal(S().Encoded, reset.Encoded);
        // Те же части, что нашёл анализ, — не правка.
        Assert.False(S().WithSections(analyzed, analyzed, 0, 128).IsEdited);
        // Повреждённые части — запись не читается (пересчитается).
        Assert.Null(MixStructure.Parse(S().Encoded + "|16;112;-1|drop@5@3"));
    }

    [Fact]
    public void NewAnalysisKeepsManualEdits()
    {
        var edited = S().WithSections(Edited, TrackSections.Sections(S(), 0, 128), 0, 128);
        var fresh = S(intro: 18, fade: 114).KeepingEdits(edited);
        Assert.Equal(20, fresh.IntroEnd);
        Assert.Equal(110, fresh.FadeStart);
        Assert.Equal(new MixStructure.Marks(18, 114, null), fresh.Analyzed);
        Assert.Equal(Edited, fresh.Manual);
        // Без правок — новый анализ как есть.
        Assert.Equal(S(intro: 18).Encoded, S(intro: 18).KeepingEdits(S()).Encoded);
    }

    [Fact]
    public void EditingOperationsKeepSectionsContiguous()
    {
        IReadOnlyList<Section> parts = [new(Kind.Intro, 0, 16), new(Kind.Main, 16, 112), new(Kind.Outro, 112, 128)];
        // Разделить в курсоре: вторая половина выделяется; у самой границы — нельзя.
        var (split, selected) = TrackSections.Splitting(parts, 64)!.Value;
        Assert.Equal(2, selected);
        Assert.Equal([new Section(Kind.Main, 16, 64), new Section(Kind.Main, 64, 112)], split.Skip(1).Take(2));
        Assert.Null(TrackSections.Splitting(parts, 16.2));
        // Вид части: одинаковые соседи сливаются.
        var dropped = TrackSections.ChangingKind(split, 2, Kind.Drop);
        Assert.Equal(new Section(Kind.Drop, 64, 112), dropped[2]);
        Assert.Equal(parts, TrackSections.ChangingKind(dropped, 2, Kind.Main));
        // Граница не ближе MinLength к соседней.
        var moved = TrackSections.MovingBoundary(parts, 1, 0.1);
        Assert.Equal(TrackSections.MinLength, moved[0].End);
        Assert.Equal(moved[0].End, moved[1].Start);
        // Дроп на участке: соседи укорачиваются, края на месте.
        var withDrop = TrackSections.Setting(Kind.Drop, 32, 48, parts);
        Assert.Equal([Kind.Intro, Kind.Main, Kind.Drop, Kind.Main, Kind.Outro], withDrop.Select(x => x.Kind));
        Assert.Equal(0, withDrop[0].Start);
        Assert.Equal(128, withDrop[^1].End);
        Assert.Equal(new MixStructure.Marks(16, 112, 32), TrackSections.MarksOf(withDrop, 0, 128));
        // Привязка к тактам (2 с), Alt — свободно.
        Assert.Equal(34, TrackSections.SnapToBar(33.2, S(), 0, 128, true));
        Assert.Equal(33.2, TrackSections.SnapToBar(33.2, S(), 0, 128, false));
    }

    [Fact]
    public void EditsAreSavedWithBoundsAndKeptByReanalysis()
    {
        var dir = Directory.CreateTempSubdirectory("donskikh-sections-").FullName;
        try
        {
            using var db = new LibraryDatabase(Path.Combine(dir, "library.sqlite"));
            var repo = new LibraryRepository(db);
            repo.UpsertTrack(new Track { FilePath = Path.Combine(dir, "a.mp3"), Title = "S", Format = "MP3", Duration = 128, DateAdded = 1 });
            var id = repo.AllTracks().Single().Id;
            repo.SaveAnalysis(id, new AnalysisValues(120, "Am", 0, 0, 128, -9, 0.9, 120, S()));
            var edited = S().WithSections(Edited, TrackSections.Sections(S(), 0, 128), 0, 128);
            repo.SaveBoundsAndHotCues(id, 1, null, [], 128, edited);
            Assert.Equal(Edited, repo.TrackById(id)!.MixStructure!.Manual);
            Assert.Equal(1, repo.TrackById(id)!.PlayStart);
            // Новый анализ и пересчёт строения не стирают правку.
            repo.SaveAnalysis(id, new AnalysisValues(120, "Am", 0, 0, 128, -9, 0.9, 120, S(intro: 18)));
            var kept = repo.TrackById(id)!.MixStructure!;
            Assert.Equal(20, kept.IntroEnd);
            Assert.Equal(18, kept.Analyzed!.IntroEnd);
            repo.SaveMixStructure(id, S(intro: 14));
            Assert.Equal(Edited, repo.TrackById(id)!.MixStructure!.Manual);
            // Сброс правки сохраняется так же.
            repo.SaveBoundsAndHotCues(id, null, null, [], 128, kept.ResettingEdits());
            Assert.False(repo.TrackById(id)!.MixStructure!.IsEdited);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }

    /// <summary>Аудит 08.12: часть целиком внутри предыдущей не даёт наезда — части идут подряд без перекрытий.</summary>
    [Fact]
    public void FittedSectionsNeverOverlap()
    {
        var parts = TrackSections.Fitted([new(TrackSections.Kind.Intro, 0, 100), new(TrackSections.Kind.Drop, 10, 20),
            new(TrackSections.Kind.Outro, 50, 200)], 0, 200);
        Assert.Equal([new TrackSections.Section(TrackSections.Kind.Intro, 0, 100), new TrackSections.Section(TrackSections.Kind.Outro, 100, 200)], parts);
        for (var k = 1; k < parts.Count; k++) Assert.Equal(parts[k - 1].End, parts[k].Start);
    }
}
