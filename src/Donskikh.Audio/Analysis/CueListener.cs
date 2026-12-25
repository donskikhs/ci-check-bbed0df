using Donskikh.Core.DJ;
using Donskikh.Core.Mixing;

namespace Donskikh.Audio.Analysis;

/// <summary>Что слышно в треке для расстановки hot cue: смены звука — для правил, вероятности по тактам — для обученной модели.</summary>
/// <param name="Novelty">Новизна тактов; пусто — не считалась.</param>
/// <param name="Probabilities">Вероятность метки на каждом такте от первой сильной доли; пусто — модель к треку не подходит.</param>
public sealed record HeardCues(double[] Novelty, double[] Probabilities)
{
    public static readonly HeardCues Nothing = new([], []);
}

/// <summary>Перенос <c>AutoHotCues.listen</c>, <c>CueModel.perBar</c> и <c>SongRepetition.chroma</c> (Mac 1.1.18).</summary>
public static class CueListener
{
    /// <summary>Части, поправленные руками, важнее модели: у такого трека метки идут по ним, прежними правилами.</summary>
    public static HeardCues Listen(float[] samples, MixStructure structure, IReadOnlyList<TrackSections.Section> sections, double? bpm, double? beatOffset,
        double duration, CueModel? model, CancellationToken ct = default)
    {
        if (!structure.HasBars || !(structure.BarLength > 0) || structure.Manual != null) return HeardCues.Nothing;
        ct.ThrowIfCancellationRequested();
        if (MixStructureAnalyzer.ComputeFrames(samples, AudioAnalyzer.AnalysisRate, ct) is not { } frames) return HeardCues.Nothing;
        ct.ThrowIfCancellationRequested();
        var means = PerBar(frames, structure.Downbeat, structure.BarLength);
        var novelty = PhraseNovelty.Novelty(means.Select(b => b[..5]).ToArray());
        if (model == null || structure.IsEdited || means.Length is < CueModel.MinBars or > CueModel.MaxBars) return new HeardCues(novelty, []);
        var rules = AutoHotCues.ByRules(sections, structure, novelty, [], 0, bpm, beatOffset, duration);
        var chroma = Chroma(samples, structure.Downbeat, structure.BarLength, ct);
        ct.ThrowIfCancellationRequested();
        // Модель училась на значениях, округлённых до тысячных.
        var input = new CueModel.Input(structure.GridBpm, structure.Downbeat, structure.BarLength, structure.PhraseBar, structure.Energy, HasMap: false,
            sections.Select(s => (TrackSections.Code(s.Kind), s.Start)).ToList(), Rounded(means), Rounded(chroma), rules.Select(c => c.Start).ToList());
        return new HeardCues(novelty, CueModel.Rows(input).Select(model.Probability).ToArray());
    }

    private static double[][] Rounded(double[][] rows) => rows.Select(r => r.Select(v => AudioAnalyzer.R(v * 1_000) / 1_000).ToArray()).ToArray();

    /// <summary>Средние признаки тактов: громкость, доля баса, бочка, малый барабан, атаки и полосы спектра.</summary>
    internal static double[][] PerBar(MixStructureAnalyzer.Frames frames, double downbeat, double barLength)
    {
        if (!(barLength > 0) || !double.IsFinite(barLength) || !(downbeat >= 0) || !double.IsFinite(downbeat)) return [];
        const int bands = MixStructureAnalyzer.BandCount;
        float[][] main = [frames.Db, frames.BassShare, frames.Kick, frames.Snare, frames.Flux];
        var result = new List<double[]>();
        while (true)
        {
            var from = AudioAnalyzer.R((downbeat + result.Count * barLength) * frames.Rate);
            var to = AudioAnalyzer.R((downbeat + (result.Count + 1) * barLength) * frames.Rate);
            if (to > frames.Db.Length || to <= from) return [.. result];
            var row = new double[main.Length + bands];
            for (var i = (int)from; i < (int)to; i++)
            {
                for (var j = 0; j < main.Length; j++) row[j] += main[j][i];
                for (var band = 0; band < bands; band++) row[main.Length + band] += frames.Shape[i * bands + band];
            }
            for (var j = 0; j < row.Length; j++) row[j] /= to - from;
            result.Add(row);
        }
    }

    /// <summary>Гармония по тактам: сколько звучит каждая из 12 нот; каждый такт нормирован (громкость не влияет).</summary>
    internal static double[][] Chroma(float[] samples, double downbeat, double barLength, CancellationToken ct = default)
    {
        const int n = AudioAnalyzer.ChromaWindow;
        const double rate = AudioAnalyzer.AnalysisRate, binHz = rate / n;
        var barCount = (int)((samples.Length / rate - downbeat) / barLength);
        if (samples.Length < n || barCount <= 0) return [];
        int low = (int)(80 / binHz), high = Math.Min(n / 2 - 1, (int)(5_000 / binHz));
        var pitchClass = new int[n / 2];
        for (var bin = 1; bin < n / 2; bin++) pitchClass[bin] = ((int)AudioAnalyzer.R(69 + 12 * Math.Log2(bin * binHz / 440)) % 12 + 12) % 12;
        var fft = new Fft(n);
        var magnitudes = new float[n / 2];
        var bars = Enumerable.Range(0, barCount).Select(_ => new double[12]).ToArray();
        var note = new double[12];
        for (var frame = 0; frame + n <= samples.Length; frame += n / 2)
        {
            ct.ThrowIfCancellationRequested();
            var index = (int)Math.Floor(((frame + n / 2.0) / rate - downbeat) / barLength);
            if (index < 0 || index >= barCount) continue;
            fft.Magnitudes(samples.AsSpan(frame, n), magnitudes);
            Array.Clear(note);
            for (var bin = low; bin <= high; bin++) note[pitchClass[bin]] += magnitudes[bin] * magnitudes[bin];
            var total = note.Sum();
            if (total > 1e-9) for (var p = 0; p < 12; p++) bars[index][p] += note[p] / total;
        }
        return bars.Select(bar => bar.Sum() is > 0 and var total ? bar.Select(v => v / total).ToArray() : bar).ToArray();
    }
}
