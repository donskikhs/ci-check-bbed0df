using Donskikh.Audio;
using Donskikh.Audio.Analysis;
using Donskikh.Core;
using Donskikh.Core.DJ;
using Donskikh.Core.Mixing;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>Итог «Расставить hot cue».</summary>
internal sealed record AutoCuesReport(int Placed = 0, int TracksWithNewCues = 0, int NotAnalyzed = 0, int NoFreePads = 0,
    int TagWriteFailures = 0, int Unavailable = 0, int Disputed = 0);

/// <summary>
/// Расставляет hot cue по частям треков (перенос <c>autoPlaceHotCues</c> Mac 1.1.17). Сначала забираются метки Serato из
/// файла — они тоже метки автора. Новые вставляются только в пустые ячейки (<c>INSERT OR IGNORE</c>): метка, поставленная
/// за это время руками, побеждает.
/// </summary>
internal static class AutoCuePlacer
{
    /// <param name="progress">Сколько треков пройдено (из фонового потока).</param>
    /// <param name="placed">У трека появились метки — обновить панель звучащего.</param>
    /// <param name="synced">Сверка с файлом закончена — показать пришедшее из Serato и спор у звучащего трека.</param>
    /// <param name="ct">Отмена — между треками или пока трек слушается; трек, которому метки уже ставятся, дописывается целиком.</param>
    public static async Task<AutoCuesReport> PlaceAsync(LibraryService library, IReadOnlyList<long> trackIds, bool writeTags,
        IProgress<int>? progress = null, Func<long, Task>? placed = null, CancellationToken ct = default,
        Func<long, CueMerge?, Task>? synced = null)
    {
        var report = new AutoCuesReport();
        var ids = trackIds.Distinct().ToList();
        for (var i = 0; i < ids.Count && !ct.IsCancellationRequested; i++)
        {
            progress?.Report(i);
            var id = ids[i];
            // Трек — из базы, а не из списка: анализ и правка частей могли закончиться уже после открытия окна.
            if (await library.Run(r => r.TrackById(id)).ConfigureAwait(false) is not { IsCueTrack: false } track) continue;
            var analysis = track.Analysis;
            var (cueIn, cueOut) = analysis != null && analysis.CueOut > analysis.CueIn ? (analysis.CueIn, analysis.CueOut) : (0, Math.Max(track.Duration, 0));
            if (TrackSections.Sections(analysis?.Structure, cueIn, cueOut) is not { Count: > 0 } sections)
            {
                report = report with { NotAnalyzed = report.NotAnalyzed + 1 };
                continue;
            }
            CueMerge? inFile;
            try { inFile = await SeratoCueSync.ImportAsync(library, track, required: true).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Что в файле — неизвестно: наши метки заняли бы ячейки меток Serato, а запись в теги стёрла бы их.
                AppLog.Warn($"Авто hot cue: файл трека #{id} недоступен: {ex.Message}");
                report = report with { Unavailable = report.Unavailable + 1 };
                continue;
            }
            // Места выбирает модель, обученная на метках автора (Mac 1.1.18); звук читается один раз. Не прочитался, мало тактов
            // или части поправлены руками — прежние правила.
            HeardCues heard;
            try { heard = await ListenAsync(library, track, sections, inFile?.Reserved ?? [], ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            if (ct.IsCancellationRequested) break; // «Отмена», пока трек слушался, — он не трогается
            var (added, full) = await library.Run(r =>
            {
                // Кнопки, занятые в файле меткой, которой в плеере нет (спор, за концом трека), — тоже заняты.
                var own = r.Cues(id);
                List<CuePoint> existing = [.. own, .. inFile?.Reserved ?? []];
                var structure = analysis?.Structure;
                IReadOnlyList<CuePoint> planned = [];
                if (CueModel.Shared is { } model && structure != null && heard.Probabilities.Length > 0)
                    planned = AutoHotCues.ByModel(model, heard.Probabilities, structure, sections, existing, id, track.Duration, (cueIn, cueOut));
                // Модели нет или на треке без меток она не выбрала ни одного места — правила: пустым трек не остаётся.
                if (planned.Count == 0 && (heard.Probabilities.Length == 0 || !own.Any(c => c.Kind == CueKind.Hot)))
                    planned = AutoHotCues.ByRules(sections, structure, heard.Novelty, existing, id, analysis?.Bpm, analysis?.BeatOffset, track.Duration, (cueIn, cueOut));
                planned = AutoHotCues.WithoutDuplicates(planned, existing, analysis?.Bpm);
                return (planned.Count == 0 ? 0 : r.ImportCues(planned, id, track.Duration, writeTags && SeratoTags.CanWrite(track.FilePath)),
                    existing.Where(c => c.Kind == CueKind.Hot).Select(c => c.Slot).Distinct().Count() >= CuePoint.SlotCount);
            }).ConfigureAwait(false);
            if (synced != null) await synced(id, inFile).ConfigureAwait(false);
            if (inFile?.Dispute != null) report = report with { Disputed = report.Disputed + 1 };
            if (inFile?.Changed > 0 && added == 0 && placed != null) await placed(id).ConfigureAwait(false);
            if (full) report = report with { NoFreePads = report.NoFreePads + 1 };
            if (added == 0) continue;
            report = report with { Placed = report.Placed + added, TracksWithNewCues = report.TracksWithNewCues + 1 };
            if (placed != null) await placed(id).ConfigureAwait(false);
            if (!writeTags || !SeratoTags.CanWrite(track.FilePath)) continue;
            try
            {
                var written = await SeratoCueSync.WriteAsync(library, track).ConfigureAwait(false);
                if (synced != null) await synced(id, written).ConfigureAwait(false);
                if (written?.Dispute != null && inFile?.Dispute == null)
                    report = report with { Disputed = report.Disputed + 1 };
            }
            catch (Exception ex) when (Core.Library.Tagging.IsReadFailure(ex))
            {
                AppLog.Warn($"Метки не записаны в файл трека #{id}: {ex.Message}");
                report = report with { TagWriteFailures = report.TagWriteFailures + 1 };
            }
        }
        if (!ct.IsCancellationRequested) progress?.Report(ids.Count);
        AppLog.Info($"Авто hot cue: {report.Placed} меток на {report.TracksWithNewCues} треках, без анализа {report.NotAnalyzed}");
        return report;
    }

    private static async Task<HeardCues> ListenAsync(LibraryService library, Track track, IReadOnlyList<TrackSections.Section> sections,
        IReadOnlyList<CuePoint> reserved, CancellationToken ct)
    {
        if (track.Analysis is not { Structure: { HasBars: true, Manual: null } structure } analysis) return HeardCues.Nothing;
        // Микс на часы: модель к нему не подходит, а чтение заняло бы гигабайты памяти — правила обойдутся частями.
        if ((track.Duration - structure.Downbeat) / structure.BarLength > CueModel.MaxBars + 1) return HeardCues.Nothing;
        var busy = (await library.Run(r => r.Cues(track.Id)).ConfigureAwait(false)).Concat(reserved).Where(c => c.Kind == CueKind.Hot).Select(c => c.Slot);
        if (busy.Distinct().Count() >= CuePoint.SlotCount) return HeardCues.Nothing;
        return await Task.Run(() =>
        {
            try
            {
                using var source = AudioDecoding.Open(track.AudioPath, track.CueStart, track.CueEnd);
                return CueListener.Listen(AudioAnalyzer.ReadMono(source, ct), structure, sections, analysis.Bpm, analysis.BeatOffset, track.Duration, CueModel.Shared, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLog.Warn($"Авто hot cue: звук трека #{track.Id} не прочитан, метки по правилам: {ex.Message}");
                return HeardCues.Nothing;
            }
        }, ct).ConfigureAwait(false);
    }
}
