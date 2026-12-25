using System.Text.Json;
using System.Text.Json.Nodes;
using Donskikh.Core.DJ;
using Donskikh.Core.Mixing;
using Kind = Donskikh.Core.Mixing.TrackSections.Kind;

namespace Donskikh.Core.Tests;

/// <summary>
/// Обученная расстановка hot cue (Mac 1.1.18). Эталоны <c>CueModelFixture.json</c> выгружены вместе с моделью: Windows обязана
/// считать то же, что обучение и Mac.
/// </summary>
public class CueModelTests
{
    private static readonly CueModel Model = CueModel.Shared!;

    private static List<(CueModel.Input Input, double[][] Rows, double[] P, int[] Bars)> Samples()
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "CueModelFixture.json")));
        return json.RootElement.EnumerateArray().Select(s =>
        {
            double N(string k) => s.GetProperty(k).GetDouble();
            T Get<T>(string k) => s.GetProperty(k).Deserialize<T>()!;
            var sections = s.GetProperty("sections").EnumerateArray().Select(x => (x[0].GetString()!, x[1].GetDouble())).ToList();
            return (new CueModel.Input(N("bpm"), N("downbeat"), N("barLength"), (int)N("phraseBar"), N("energy"), s.GetProperty("map").GetArrayLength() > 0,
                sections, Get<double[][]>("perBar"), Get<double[][]>("chroma"), Get<double[]>("rules")), Get<double[][]>("X"), Get<double[]>("p"), Get<int[]>("bars"));
        }).ToList();
    }

    [Fact]
    public void MatchesTraining()
    {
        var all = Samples();
        Assert.True(all.Count >= 3);
        foreach (var (input, reference, p, bars) in all)
        {
            var rows = CueModel.Rows(input);
            Assert.Equal(reference.Length, rows.Length);
            for (var bar = 0; bar < rows.Length; bar++)
            {
                Assert.Equal(CueModel.FeatureCount, rows[bar].Length);
                for (var f = 0; f < rows[bar].Length; f++)
                    Assert.True(Math.Abs(rows[bar][f] - reference[bar][f]) <= 1e-6 * Math.Max(1, Math.Abs(reference[bar][f])),
                        $"такт {bar}, признак {f}: {rows[bar][f]}, при обучении {reference[bar][f]}");
            }
            var mine = rows.Select(Model.Probability).ToArray();
            // Значение ровно на пороге ветки последним знаком числа может уйти в соседнюю — у единичных тактов, на волосок.
            var differences = mine.Zip(p, (a, b) => Math.Abs(a - b)).ToList();
            Assert.True(differences.Count(d => d > 1e-9) <= 1);
            Assert.True(differences.Max() < 0.001);
            Assert.Equal(bars, Model.Choose(mine));
        }
    }

    [Fact]
    public void BrokenModelIsRejected()
    {
        using var stream = typeof(CueModel).Assembly.GetManifestResourceStream("CueModel.json")!;
        var good = new StreamReader(stream).ReadToEnd();
        CueModel? With(Action<JsonObject> change)
        {
            var copy = JsonNode.Parse(good)!.AsObject();
            change(copy);
            return CueModel.Parse(System.Text.Encoding.UTF8.GetBytes(copy.ToJsonString()));
        }
        void Trees(JsonObject o, string tree) => o["ensembles"] = JsonNode.Parse($$"""[{"base":0,"trees":[{{tree}}]}]""");
        Assert.NotNull(With(_ => { }));
        Assert.Null(With(o => o["version"] = 2));
        Assert.Null(With(o => o["features"] = 69));
        Assert.Null(With(o => o["ensembles"] = new JsonArray()));
        Assert.Null(With(o => Trees(o, "null")));
        Assert.Null(With(o => Trees(o, """{"f":[0,-1],"t":[0,0],"l":[0,0],"r":[1,0],"v":[0,1]}"""))); // ветка на саму себя — бесконечный обход
        Assert.Null(With(o => Trees(o, """{"f":[0,-1],"t":[0,0],"l":[1,0],"r":[9,0],"v":[0,1]}""")));
        Assert.Null(CueModel.Parse("{}"u8));
        Assert.Null(CueModel.Parse("не json"u8));
    }

    [Fact]
    public void TooFewOrTooManyBarsGiveNothing()
    {
        var input = Samples()[0].Input;
        var bars = input.PerBar;
        Assert.Empty(CueModel.Rows(input with { PerBar = bars[..(CueModel.MinBars - 1)] }));
        Assert.Empty(CueModel.Rows(input with { PerBar = Enumerable.Range(0, CueModel.MaxBars + 1).Select(i => bars[i % bars.Length]).ToArray() }));
        Assert.Empty(CueModel.Rows(input with { PerBar = [] }));
    }

    // ── Места → метки ─────────────────────────────────────────────────────────

    private static MixStructure Structure(int bars, double downbeat = 0.1) =>
        new(120, downbeat, 1, 0, 0, bars * 2, null, 5, Enumerable.Repeat((byte)8, bars).ToArray(), Enumerable.Repeat((byte)9, bars).ToArray());

    private static double[] P(Dictionary<int, double> places) => Enumerable.Range(0, 60).Select(i => places.GetValueOrDefault(i, 0.01)).ToArray();
    private static CuePoint Hot(int slot, double start) => new() { TrackId = 7, Kind = CueKind.Hot, Slot = slot, Start = start };

    private static IReadOnlyList<CuePoint> Place(double[] p, IReadOnlyList<CuePoint>? existing = null, (double, double)? bounds = null) =>
        AutoHotCues.ByModel(Model, p, Structure(p.Length), [new(Kind.Intro, 0, 16), new(Kind.Main, 16, 200)], existing ?? [], 7, p.Length * 2, bounds);

    [Fact]
    public void CuesGoInOrderWithNamesAndColors()
    {
        var cues = Place(P(new() { [0] = 0.9, [8] = 0.5, [16] = 0.95, [18] = 0.6, [24] = 0.1 })); // 18-й — слишком близко к 16-му, 24-й — ниже порога
        Assert.Equal([0.1, 16.1, 32.1], cues.Select(c => c.Start));
        Assert.Equal([0, 1, 2], cues.Select(c => c.Slot));
        Assert.Equal(AutoHotCues.Colors.Take(3), cues.Select(c => c.Color));
        Assert.Equal([TrackSections.Title(Kind.Intro), TrackSections.Title(Kind.Main), TrackSections.Title(Kind.Main)], cues.Select(c => c.Name));
    }

    [Fact]
    public void AuthorCuesKeepPlacesAndPads()
    {
        // Метка автора на 17-м такте, на слове: рядом новая не ставится, кнопка не занимается.
        var cues = Place(P(new() { [0] = 0.9, [16] = 0.95, [13] = 0.9, [24] = 0.8 }), [Hot(1, 32.6)]);
        Assert.Equal([(0, 0.1), (2, 48.1)], cues.Select(c => (c.Slot, c.Start)));
        var many = P(Enumerable.Range(0, 14).ToDictionary(i => i * 4, i => 0.5 + i / 100.0));
        Assert.Equal(CuePoint.SlotCount, Place(many).Count);
        var taken = Enumerable.Range(0, 7).Select(i => Hot(i, 118 + i / 10.0)).ToList();
        Assert.Equal([(7, 104.1)], Place(many, taken).Select(c => (c.Slot, c.Start))); // одна свободная — самое вероятное место
        Assert.Empty(Place(many, [.. taken, Hot(7, 119)]));
    }

    [Fact]
    public void StaysInsideSound()
    {
        Assert.Equal([16.1], Place(P(new() { [0] = 0.9, [8] = 0.9, [40] = 0.9 }), bounds: (10, 60)).Select(c => c.Start));
        Assert.Equal([0.1], Place(P(new() { [0] = 0.9 }), bounds: (0.15, 60)).Select(c => c.Start)); // первый удар чуть раньше начала звучания
    }

    // ── Правила: смена звука и фразы ──────────────────────────────────────────

    /// <summary>40 тактов: до 16-го тихо, с 16-го по 32-й громко, с бочкой и басом, дальше снова тихо.</summary>
    private static double[] Novelty() => PhraseNovelty.Novelty(Enumerable.Range(0, 40).Select(k =>
    {
        var wobble = k * 7 % 5 * 0.01;
        return k is >= 16 and < 32 ? new[] { -8 + wobble, 0.5 + wobble, 1 + wobble, 0.2 + wobble, 0.6 + wobble }
            : [-20 + wobble, 0.1 + wobble, 0.05 + wobble, 0.2 + wobble, 0.2 + wobble];
    }).ToArray());

    [Fact]
    public void CueMovesToSoundChange()
    {
        var novelty = Novelty();
        Assert.Equal(41, novelty.Length);
        Assert.Contains(Array.IndexOf(novelty, novelty.Max()), (int[])[16, 32]);
        Assert.True(novelty[16] >= PhraseNovelty.Minimum && novelty[24] < novelty[16]);
        // 14-й такт → 16-й; 33 с — тоже к 16-му, вторая метка там не нужна; у 24-го границы рядом нет.
        var refined = PhraseNovelty.Refined([Hot(0, 0), Hot(1, 28), Hot(2, 33), Hot(3, 48)], novelty, 0, 2, 80);
        Assert.Equal([(0, 0), (1, 32), (3, 48)], refined.Select(c => (c.Slot, c.Start)));
        Assert.Equal([5.0], PhraseNovelty.Refined([Hot(0, 5)], [], 0, 2, 80).Select(c => c.Start));
        Assert.Empty(PhraseNovelty.Novelty(new double[15][]));
    }

    [Fact]
    public void PhraseCuesNeedRoomAndChange()
    {
        double[] Plan(Dictionary<int, double> novelty, IReadOnlyList<CuePoint>? existing = null, double duration = 100) =>
            PhraseNovelty.AddingPhraseCues([Hot(0, 1)], existing ?? [], Structure(48, 1), [], 7, duration,
                Enumerable.Range(0, 49).Select(i => novelty.GetValueOrDefault(i)).ToArray()).Select(c => c.Start).ToArray();
        Assert.Equal([1, 17, 33, 49], Plan(new() { [16] = 0.3, [24] = 0.1 }));
        Assert.Equal([1, 17, 49], Plan(new() { [24] = 0.2 }));
        Assert.Equal([1, 17], Plan(new() { [16] = 0.09 }));
        Assert.Equal([1, 17, 49], Plan(new() { [16] = 0.3, [24] = 0.3 }, [Hot(7, 35)])); // рядом своя метка
        Assert.Equal([1], Plan(new() { [16] = 0.3 }, [Hot(7, 12)])); // нет метки на 9-м
        Assert.Equal([1, 17, 33], Plan(new() { [16] = 0.3, [24] = 0.3 }, duration: 40));
        Assert.Equal([1, 17], Plan(new() { [16] = 0.3, [24] = 0.3 }, Enumerable.Range(1, 6).Select(i => Hot(i, 60 + i)).ToList())); // кнопки кончились
    }

    /// <summary>Часть с 3,2 с сдвигалась к первому такту и вставала до начала звучания (Codex §131).</summary>
    [Fact]
    public void RulesStayInsideSoundAndRespectManualParts()
    {
        var novelty = new double[41];
        novelty[0] = 0.5;
        var s = Structure(40, 0);
        TrackSections.Section[] parts = [new(Kind.Main, 3.2, 80)];
        var cues = AutoHotCues.ByRules(parts, s, novelty, [], 7, null, null, 80, (3.2, 80));
        Assert.Equal(3.2, cues[0].Start);
        Assert.All(cues, c => Assert.InRange(c.Start, 3.1, 80));
        // Части поправлены руками — без сдвигов и дополнений.
        Assert.Equal([3.2], AutoHotCues.ByRules(parts, s with { Manual = parts }, novelty, [], 7, null, null, 80, (3.2, 80)).Select(c => c.Start));
        // Сдвиг привёл к стоящей метке автора — новая не ставится.
        Assert.DoesNotContain(AutoHotCues.ByRules(parts, s, novelty, [Hot(5, 0.1)], 7, null, null, 80), c => c.Start < 4);
    }
}
