using Donskikh.Audio.Analysis;
using Donskikh.Core.DJ;
using Donskikh.Core.Mixing;

namespace Donskikh.Audio.Tests;

/// <summary>Расстановка hot cue по звуку: признаки тактов, гармония, модель (Mac 1.1.18).</summary>
public sealed class CueListenerTests
{
    [Fact]
    public void ListensToDanceTrackAndStepsAsideForManualParts()
    {
        var audio = MixStructureTests.DanceTrack();
        var analysis = AudioAnalyzer.Analyze(audio, AudioAnalyzer.AnalysisRate);
        var s = analysis.Structure!;
        var sections = TrackSections.Sections(s, analysis.CueIn, analysis.CueOut)!;
        HeardCues Heard(MixStructure structure, CueModel? model) =>
            CueListener.Listen(audio, structure, sections, analysis.Bpm, analysis.BeatOffset, 106, model);

        var heard = Heard(s, CueModel.Shared);
        Assert.InRange(heard.Probabilities.Length, 55, 57);
        Assert.Equal(heard.Probabilities.Length + 1, heard.Novelty.Length);
        // «Дроп» с басом на 16-м такте: звук меняется именно там.
        Assert.True(heard.Novelty[16] > PhraseNovelty.Minimum);
        var cues = AutoHotCues.ByModel(CueModel.Shared!, heard.Probabilities, s, sections, [], 1, 106, (analysis.CueIn, analysis.CueOut));
        Assert.NotEmpty(cues);
        Assert.All(cues.Zip(cues.Skip(1)), p => Assert.True(p.Second.Start - p.First.Start > 3.9 * s.BarLength));

        Assert.Empty(Heard(s, null).Probabilities);
        Assert.NotEmpty(Heard(s, null).Novelty);
        Assert.Equal(HeardCues.Nothing, Heard(s with { Manual = sections }, CueModel.Shared));
        Assert.Empty(Heard(s.Edited(new MixStructure.Marks(20, 80, null), 0, 105), CueModel.Shared).Probabilities);
    }

    /// <summary>Каждый такт — своя нота: хрома показывает её, громкость не влияет, тишина — нули.</summary>
    [Fact]
    public void ChromaNamesNoteOfEachBar()
    {
        const int rate = 22050;
        var samples = new float[rate * 8 + 100];
        double[] notes = [440, 261.63, 0, 329.63]; // ля, до, тишина, ми
        for (var i = 0; i < rate * 8; i++) samples[i] = (float)((i < rate * 2 ? 0.02 : 0.5) * Math.Sin(2 * Math.PI * notes[i / (rate * 2)] * i / rate));
        var chroma = CueListener.Chroma(samples, 0, 2);
        Assert.Equal(4, chroma.Length);
        Assert.Equal([9, 0, 4], new[] { 0, 1, 3 }.Select(b => Array.IndexOf(chroma[b], chroma[b].Max())));
        Assert.All(new[] { 0, 1, 3 }, b => Assert.Equal(1, chroma[b].Sum(), 6));
        Assert.Empty(CueListener.Chroma(new float[100], 0, 2));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => CueListener.Chroma(samples, 0, 2, cts.Token));
    }
}
