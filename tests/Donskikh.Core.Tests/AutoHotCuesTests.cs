using Donskikh.Core.DJ;
using Section = Donskikh.Core.Mixing.TrackSections.Section;
using Kind = Donskikh.Core.Mixing.TrackSections.Kind;

namespace Donskikh.Core.Tests;

/// <summary>Hot cue на начала частей трека; метки автора не трогаются (перенос AutoCues115Tests с Mac).</summary>
public sealed class AutoHotCuesTests
{
    private const double Bpm = 120; // доля — 0,5 с, такт — 2 с

    private static readonly Section[] Typical =
    [
        new(Kind.Intro, 0, 32), new(Kind.Main, 32, 96), new(Kind.Breakdown, 96, 128), new(Kind.Buildup, 128, 144),
        new(Kind.Drop, 144, 160), new(Kind.Main, 160, 224), new(Kind.Outro, 224, 256),
    ];

    private static CuePoint Hot(int slot, double start) => new() { TrackId = 7, Kind = CueKind.Hot, Slot = slot, Start = start };

    private static IReadOnlyList<CuePoint> Plan(Section[] sections, params CuePoint[] existing) =>
        AutoHotCues.Plan(sections, existing, 7, Bpm, 0, 260);

    [Fact]
    public void EmptyTrackGetsCuesInOrderWithSeratoColorsAndPartNames()
    {
        var cues = Plan(Typical);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6], cues.Select(c => c.Slot));
        Assert.Equal([0, 32, 96, 128, 144, 160, 224], cues.Select(c => c.Start));
        Assert.Equal(["Вступление", "Основная часть", "Брейк", "Подъём", "Дроп", "Основная часть", "Концовка"], cues.Select(c => c.Name));
        Assert.Equal(["CC0000", "CC8800", "0000CC", "00CC00", "CCCC00", "CC00CC", "00CCCC"], cues.Select(c => c.Color));
        Assert.All(cues, c => Assert.True(c is { Kind: CueKind.Hot, TrackId: 7, Origin: CueOrigin.User } && c.IsValid(260)));
    }

    /// <summary>Синий и жёлтый не стоят рядом: между ними зелёный (просьба автора 09.12).</summary>
    [Fact]
    public void BlueAndYellowAreNotNeighbours()
    {
        Assert.Equal(CuePoint.SlotCount, AutoHotCues.Colors.Distinct().Count());
        foreach (var (a, b) in AutoHotCues.Colors.Zip(AutoHotCues.Colors.Skip(1)))
            Assert.False(new HashSet<string> { a, b }.SetEquals(["0000CC", "CCCC00"]));
    }

    [Fact]
    public void AuthorCuesAreKeptAndOnlyEmptyPadsFilled()
    {
        var mine = Hot(0, 50) with { Name = "моя" };
        var serato = Hot(3, 96.2) with { Origin = CueOrigin.Serato }; // почти на брейке (ближе доли)
        var cues = Plan(Typical, mine, serato);
        Assert.Equal([1, 2, 4, 5, 6, 7], cues.Select(c => c.Slot));
        Assert.Equal([0, 32, 128, 144, 160, 224], cues.Select(c => c.Start));
    }

    [Fact]
    public void MorePartsThanPadsKeepsDropsBreaksFirstInTimeOrder()
    {
        Kind[] kinds = [Kind.Intro, Kind.Main, Kind.Breakdown, Kind.Buildup, Kind.Drop, Kind.Main, Kind.Breakdown, Kind.Buildup, Kind.Drop, Kind.Main, Kind.Outro];
        var sections = kinds.Select((k, i) => new Section(k, i * 16, i * 16 + 16)).ToArray();
        var cues = Plan(sections, Enumerable.Range(0, 5).Select(i => Hot(i, 250 + i)).ToArray());
        Assert.Equal([5, 6, 7], cues.Select(c => c.Slot));
        Assert.Equal(["Брейк", "Дроп", "Дроп"], cues.Select(c => c.Name));
        Assert.Equal([32, 64, 128], cues.Select(c => c.Start));
    }

    [Fact]
    public void FullPadsGiveNothing() =>
        Assert.Empty(Plan(Typical, Enumerable.Range(0, 8).Select(i => Hot(i, i + 0.25)).ToArray()));

    [Fact]
    public void StartsSnapToBeatAndStayInsideTrack()
    {
        Assert.Equal([0, 32], Plan([new(Kind.Intro, 0.1, 31.8), new(Kind.Drop, 31.8, 300)]).Select(c => c.Start));
        Assert.Empty(Plan([new(Kind.Outro, 261, 270)]));
        // Ближайшая доля — за концом файла: метка остаётся внутри трека.
        var last = Assert.Single(AutoHotCues.Plan([new(Kind.Outro, 9.9, 10)], [], 7, Bpm, 0, 9.95));
        Assert.True(last.IsValid(9.95), $"{last.Start}");
    }

    [Fact]
    public void LoopsDoNotBlockHotPads() =>
        Assert.Equal(0, Plan(Typical, new CuePoint { TrackId = 7, Kind = CueKind.Loop, Slot = 0, Start = 0, End = 4 })[0].Slot);

    [Theory]
    [InlineData(null, null)]
    [InlineData(double.NaN, 0.0)]
    [InlineData(0.0, 0.0)]
    [InlineData(120.0, null)]
    public void WithoutGridCuesStandExactlyAtPartStarts(double? bpm, double? offset)
    {
        Section[] sections = [new(Kind.Intro, 0.13, 31.87), new(Kind.Drop, 31.87, 60), new(Kind.Main, 32.1, 70), new(Kind.Main, double.NaN, 80)];
        // Третья часть ближе полсекунды ко второй — вторая метка рядом не нужна; испорченное время пропускается.
        Assert.Equal([0.13, 31.87], AutoHotCues.Plan(sections, [], 7, bpm, offset, 100).Select(c => c.Start));
        Assert.Empty(AutoHotCues.Plan(sections, [], 7, bpm, offset, 0));
    }
}
