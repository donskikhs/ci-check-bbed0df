using System.Globalization;
using Donskikh.Core.Models;

namespace Donskikh.Core.Database;

/// <summary>Результат анализа для записи в медиатеку (поля — как у <c>TrackAnalysis</c> на Mac).</summary>
public sealed record AnalysisValues(
    double? Bpm, string? Key, double? BeatOffset, double CueIn, double CueOut, double Loudness, double? GridConfidence,
    double? DisplayBpm, Mixing.MixStructure? Structure = null)
{
    public string? Camelot => Key is { } k ? Core.Camelot.FromKey(k) : null;
}

/// <summary>Анализ BPM, тональности и сетки — те же запросы, что в <c>TrackRepository.swift</c>.</summary>
public sealed partial class LibraryRepository
{
    /// <summary>
    /// Треки, ждущие анализа, от новых к старым, пачкой после <paramref name="before"/>.
    /// <paramref name="untaggedOnly"/> — только те, у кого в тегах нет темпа или тональности (их — первыми).
    /// </summary>
    public IReadOnlyList<Track> TracksNeedingAnalysis(int limit, long? before = null, bool untaggedOnly = false)
    {
        var untagged = untaggedOnly
            ? " AND (t.bpm IS NULL OR t.bpm <= 0 OR t.musical_key IS NULL OR TRIM(t.musical_key) = '')" : "";
        using var cmd = Command($"""
            SELECT {Columns} FROM tracks t
            WHERE t.analyzed_at IS NULL AND t.analysis_failed_at IS NULL AND t.is_missing = 0 AND t.id < $cursor{untagged}
            ORDER BY t.id DESC LIMIT $limit
            """, null, ("$cursor", before ?? long.MaxValue), ("$limit", limit));
        using var r = cmd.ExecuteReader();
        var list = new List<Track>();
        while (r.Read()) list.Add(ReadTrack(r));
        return list;
    }

    /// <summary>
    /// Сохраняет анализ. BPM и тональность из тегов не трогаются — анализ заполняет только пустые
    /// (их можно поправить в редакторе тегов).
    /// </summary>
    public void SaveAnalysis(long trackId, AnalysisValues a, double? at = null)
    {
        // Разметка частей, поправленная руками, переживает повторный анализ (и анализ без строения) — Mac 1.1.14.
        var structure = KeepingEdits(trackId, a.Structure);
        Run("""
            UPDATE tracks SET
                analyzed_bpm = $bpm, analyzed_key = $key, beat_offset = $offset, cue_in = $in, cue_out = $out, loudness = $loud,
                analyzed_at = $at, grid_confidence = $grid,
                analysis_failed_at = NULL, analysis_error = NULL, mix_structure = $structure,
                bpm = COALESCE(bpm, $display),
                musical_key = COALESCE(musical_key, $key),
                camelot_key = COALESCE(camelot_key, $camelot)
            WHERE id = $id
            """,
            ("$bpm", (object?)a.Bpm ?? DBNull.Value), ("$key", (object?)a.Key ?? DBNull.Value),
            ("$offset", (object?)a.BeatOffset ?? DBNull.Value), ("$in", a.CueIn), ("$out", a.CueOut), ("$loud", a.Loudness),
            ("$at", at ?? Now()), ("$grid", (object?)a.GridConfidence ?? DBNull.Value),
            ("$display", (object?)a.DisplayBpm ?? DBNull.Value), ("$camelot", (object?)a.Camelot ?? DBNull.Value),
            ("$structure", (object?)structure?.Encoded ?? DBNull.Value),
            ("$id", trackId));
    }

    private Mixing.MixStructure? StoredStructure(long trackId) =>
        Mixing.MixStructure.Parse(Scalar("SELECT mix_structure FROM tracks WHERE id = $id", ("$id", trackId)) as string);

    private Mixing.MixStructure? KeepingEdits(long trackId, Mixing.MixStructure? fresh)
    {
        var previous = StoredStructure(trackId);
        return fresh?.KeepingEdits(previous) ?? (previous is { IsEdited: true } ? previous : null);
    }

    /// <summary>Строение, посчитанное позже анализа (у треков, проанализированных до появления строения).</summary>
    public void SaveMixStructure(long trackId, Mixing.MixStructure structure) =>
        Run("UPDATE tracks SET mix_structure = $s WHERE id = $id", ("$s", structure.KeepingEdits(StoredStructure(trackId)).Encoded), ("$id", trackId));

    /// <summary>Файл на месте, но звук не читается: ошибка запоминается, трек снова в очереди после «Проанализировать заново».</summary>
    public void MarkAnalysisFailed(long trackId, string message) =>
        Run("UPDATE tracks SET analysis_failed_at = $at, analysis_error = $msg WHERE id = $id AND analyzed_at IS NULL",
            ("$at", Now()), ("$msg", message), ("$id", trackId));

    public void ResetAnalysis(IEnumerable<long> trackIds)
    {
        using var tx = C.BeginTransaction();
        foreach (var id in trackIds)
            Run("UPDATE tracks SET analyzed_at = NULL, analysis_failed_at = NULL, analysis_error = NULL WHERE id = $id", tx, ("$id", id));
        tx.Commit();
    }

    public int CountNeedingAnalysis() => Convert.ToInt32(Scalar(
        "SELECT COUNT(*) FROM tracks WHERE analyzed_at IS NULL AND analysis_failed_at IS NULL AND is_missing = 0"), CultureInfo.InvariantCulture);

    public (int Analyzed, int Failed, int Total) AnalysisCounts()
    {
        int Count(string sql) => Convert.ToInt32(Scalar(sql), CultureInfo.InvariantCulture);
        return (Count("SELECT COUNT(*) FROM tracks WHERE analyzed_at IS NOT NULL"),
            Count("SELECT COUNT(*) FROM tracks WHERE analyzed_at IS NULL AND analysis_failed_at IS NOT NULL"),
            Count("SELECT COUNT(*) FROM tracks"));
    }
}
