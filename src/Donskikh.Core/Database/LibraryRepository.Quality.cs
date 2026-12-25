using Donskikh.Core.Models;
using Donskikh.Core.Sound;
using Microsoft.Data.Sqlite;

namespace Donskikh.Core.Database;

/// <summary>Проверка качества по спектру (столбцы <c>quality_*</c>, миграция 025) — как в <c>TrackRepository.swift</c>.</summary>
public sealed partial class LibraryRepository
{
    /// <summary>
    /// Сохраняет итог. <paramref name="read"/> — трек, по которому он получен: если за время проверки запись сменила файл,
    /// отрезок образа или дату файла, итог относится к прежнему звуку и не пишется (false).
    /// </summary>
    public bool SaveQuality(Track read, QualityResult result, double? at = null) => Run("""
        UPDATE tracks SET quality_verdict = $v, quality_cutoff = $c, quality_kbps = $k, quality_checked_at = $at
        WHERE id = $id AND file_path = $path AND media_path IS $media AND cue_start IS $start AND cue_end IS $end AND file_modified IS $modified
        """,
        ("$v", (int)result.Verdict), ("$c", (object?)result.CutoffHz ?? DBNull.Value), ("$k", (object?)result.EstimatedKbps ?? DBNull.Value),
        ("$at", at ?? Now()), ("$id", read.Id), ("$path", read.FilePath), ("$media", (object?)read.MediaPath ?? DBNull.Value),
        ("$start", (object?)read.CueStart ?? DBNull.Value), ("$end", (object?)read.CueEnd ?? DBNull.Value),
        ("$modified", (object?)read.FileModified ?? DBNull.Value)) > 0;

    /// <summary>Неизвестный итог (из будущей версии) или незаконченная запись — как непроверенный.</summary>
    private static QualityResult? ReadQuality(SqliteDataReader r, int o) =>
        Int(r, o) is { } raw && Enum.IsDefined((QualityVerdict)raw) && !r.IsDBNull(o + 3)
            ? new QualityResult((QualityVerdict)raw, Dbl(r, o + 1), Int(r, o + 2)) : null;
}
