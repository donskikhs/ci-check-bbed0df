using Avalonia.Threading;
using Donskikh.Audio;
using Donskikh.Audio.Analysis;
using Donskikh.Core;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Строение треков для автосведения у треков, проанализированных до его появления (Mac 1.1.5): считается во время
/// игры, в фоне (чтение файла 1–3 с), не больше двух треков сразу, и сохраняется в медиатеку.
/// </summary>
public sealed partial class PlayerController
{
    private readonly Dictionary<long, MixStructure> _structureCache = [];
    private readonly HashSet<long> _structureInFlight = [];
    private readonly HashSet<long> _structureFailed = [];

    /// <summary>Посчитано строений за этот запуск (для проверок).</summary>
    internal int StructuresComputed { get; private set; }

    /// <summary>Трек со строением из памяти, если в базе его ещё не было.</summary>
    internal Track WithStructure(Track track) =>
        track.Analysis != null && (_editedStructures.TryGetValue(track.Id, out var s)
            || track.MixStructure == null && _structureCache.TryGetValue(track.Id, out s))
            ? track with { MixStructure = s } : track;

    /// <summary>Части, поправленные в «Границах и метках» за этот запуск: важнее строения в треках очереди (там — прежнее).</summary>
    private readonly Dictionary<long, MixStructure> _editedStructures = [];

    /// <summary>
    /// Части трека поправили руками: дальше сведение берёт новые границы; подготовленный (ещё не начатый) переход
    /// с этим треком строится заново.
    /// </summary>
    internal void StructureEdited(long trackId, MixStructure structure)
    {
        _editedStructures[trackId] = structure;
        if (_prepared is { } p && _service.TransitionProgress == null && (p.Track.Id == trackId || p.OutgoingId == trackId))
        {
            CancelPreparedMix();
            PrepareNext();
            Changed?.Invoke();
        }
    }

    internal void EnsureStructure(Track track)
    {
        if (track.Analysis is not { Bpm: not null } analysis || track.MixStructure != null || _library == null
            || _structureCache.ContainsKey(track.Id) || _structureFailed.Contains(track.Id)
            || _structureInFlight.Contains(track.Id) || _structureInFlight.Count >= 2) return;
        _structureInFlight.Add(track.Id);
        var library = _library;
        _ = Task.Run(() =>
        {
            MixStructure? structure = null;
            try
            {
                using var source = AudioDecoding.Open(track.AudioPath, track.CueStart, track.CueEnd);
                var samples = AudioAnalyzer.ReadMono(source);
                structure = MixStructureAnalyzer.Analyze(samples, AudioAnalyzer.AnalysisRate, analysis.Bpm, analysis.BeatOffset,
                    analysis.CueIn, analysis.CueOut, analysis.Loudness);
            }
            catch (Exception ex) { AppLog.Warn($"Строение трека #{track.Id} не посчитано: {ex.Message}"); }
            Dispatcher.UIThread.Post(() =>
            {
                _structureInFlight.Remove(track.Id);
                if (structure == null) { _structureFailed.Add(track.Id); return; }
                _structureCache[track.Id] = structure;
                StructuresComputed++;
                AppLog.Info($"Строение трека #{track.Id} посчитано: {structure.Bars.Length} тактов");
                _ = library.Run(r => r.SaveMixStructure(track.Id, structure));
            });
        });
    }
}
