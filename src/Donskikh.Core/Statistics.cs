using System.Globalization;
using System.Text;
using Donskikh.Core.Database;
using Microsoft.Data.Sqlite;

namespace Donskikh.Core;

/// <summary>Период статистики (как <c>StatisticsPeriod</c> на Mac).</summary>
public enum StatisticsPeriod { Week, Month, Year, All }

public static class StatisticsPeriods
{
    public static readonly StatisticsPeriod[] All = [StatisticsPeriod.Week, StatisticsPeriod.Month, StatisticsPeriod.Year, StatisticsPeriod.All];

    public static string Title(this StatisticsPeriod p) => p switch
    {
        StatisticsPeriod.Week => Localizer.T("7 дней"), StatisticsPeriod.Month => Localizer.T("30 дней"), StatisticsPeriod.Year => Localizer.T("Год"), _ => Localizer.T("Всё время"),
    };

    /// <summary>Начало периода (секунды Unix); null — вся история.</summary>
    public static double? Start(this StatisticsPeriod p, double now) => p switch
    {
        StatisticsPeriod.Week => now - 7 * 86400, StatisticsPeriod.Month => now - 30 * 86400, StatisticsPeriod.Year => now - 365 * 86400, _ => null,
    };
}

/// <summary>
/// Засчитанное прослушивание (как <c>ListeningSession</c> на Mac): трек засчитывается, когда прослушана половина
/// или 4 минуты; в историю пишется реально прослушанное время.
/// </summary>
public sealed class ListeningSession(long trackId, double duration, string origin, string? mixMode)
{
    public const double MaximumThreshold = 240;
    public long TrackId { get; } = trackId;
    public double Duration { get; } = duration;
    public string Origin { get; } = origin;
    public string? MixMode { get; } = mixMode;
    public double Listened { get; private set; }
    public long? HistoryId { get; set; }
    public bool IsCounted { get; private set; }

    public static double Threshold(double duration) =>
        double.IsFinite(duration) && duration > 0 ? Math.Min(duration * 0.5, MaximumThreshold) : MaximumThreshold;

    /// <summary>Добавить прослушанное (за шаг не больше 2 с — защита от скачков часов). true — трек засчитан только что.</summary>
    public bool Advance(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return false;
        Listened += Math.Min(seconds, 2);
        if (IsCounted || Listened < Threshold(Duration)) return false;
        IsCounted = true;
        return true;
    }
}

/// <summary>Статистика прослушивания по <c>play_history</c> — перенос <c>StatisticsRepository.swift</c>.</summary>
public static class Statistics
{
    public sealed record Summary(int Plays, double ListenedSeconds, int DistinctTracks, int DistinctArtists);
    public sealed record TopTrack(long Id, string Title, string? Artist, int Plays, double ListenedSeconds);
    public sealed record TopGroup(string Name, string? Detail, int Plays, double ListenedSeconds);
    public sealed record Day(DateTime Date, int Plays, double ListenedSeconds);
    public sealed record Bucket(string Label, int Plays);

    public sealed record Report
    {
        public Summary Summary { get; init; } = new(0, 0, 0, 0);
        public IReadOnlyList<TopTrack> TopTracks { get; init; } = [];
        public IReadOnlyList<TopGroup> TopArtists { get; init; } = [];
        public IReadOnlyList<TopGroup> TopAlbums { get; init; } = [];
        public IReadOnlyList<Day> Days { get; init; } = [];
        public IReadOnlyList<Bucket> Tempos { get; init; } = [];
        public IReadOnlyList<Bucket> Keys { get; init; } = [];
        public double? AverageBpm { get; init; }
        public IReadOnlyList<Bucket> Origins { get; init; } = [];
        public IReadOnlyList<Bucket> Transitions { get; init; } = [];
    }

    public sealed record HistoryRow(double PlayedAt, string Title, string? Artist, string? Album, string? Genre, double Duration,
        double ListenedSeconds, double? Bpm, string? Key, string FilePath, string Origin, string? MixMode);

    /// <summary>Время прослушивания записи: реальное, а у старых записей (0) — длительность трека.</summary>
    private const string Listened = "(CASE WHEN h.listened_seconds > 0 THEN h.listened_seconds ELSE t.duration END)";
    private const string Artist = "COALESCE(NULLIF(TRIM(t.artist), ''), NULLIF(TRIM(t.album_artist), ''), '')";
    private const string From = "FROM play_history h JOIN tracks t ON t.id = h.track_id WHERE h.played_at >= $since";

    public static Report Make(LibraryDatabase db, StatisticsPeriod period, int limit = 10, double? now = null, TimeSpan? utcOffset = null)
    {
        var current = now ?? LibraryRepository.Now();
        var since = period.Start(current) ?? double.MinValue;
        var offset = (utcOffset ?? TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.FromUnixTimeSeconds((long)current))).TotalSeconds;
        var c = db.Connection;
        List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string, object)[] args)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$since", since);
            foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
            using var r = cmd.ExecuteReader();
            var list = new List<T>();
            while (r.Read()) list.Add(map(r));
            return list;
        }
        static string? S(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
        static double? D(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
        var summary = Query($"SELECT COUNT(*), COALESCE(SUM({Listened}), 0), COUNT(DISTINCT h.track_id), COUNT(DISTINCT lower({Artist})) {From}",
            r => new Summary(r.GetInt32(0), r.GetDouble(1), r.GetInt32(2), r.GetInt32(3))).FirstOrDefault() ?? new Summary(0, 0, 0, 0);
        var tracks = Query($"""
            SELECT t.id, t.title, t.artist, COUNT(*) AS plays, SUM({Listened}) {From}
            GROUP BY h.track_id ORDER BY plays DESC, MAX(h.played_at) DESC LIMIT $limit
            """, r => new TopTrack(r.GetInt64(0), r.GetString(1), S(r, 2), r.GetInt32(3), r.GetDouble(4)), ("$limit", limit));
        var artists = Query($"""
            SELECT {Artist} AS name, COUNT(*) AS plays, SUM({Listened}) {From}
            GROUP BY name COLLATE NOCASE ORDER BY plays DESC, name LIMIT $limit
            """, r => new TopGroup(r.GetString(0), null, r.GetInt32(1), r.GetDouble(2)), ("$limit", limit));
        var albums = Query($"""
            SELECT t.album, {Artist} AS name, COUNT(*) AS plays, SUM({Listened}) {From}
              AND NULLIF(TRIM(t.album), '') IS NOT NULL
            GROUP BY t.album COLLATE NOCASE, name COLLATE NOCASE ORDER BY plays DESC, t.album LIMIT $limit
            """, r => new TopGroup(r.GetString(0), r.GetString(1).Length == 0 ? null : r.GetString(1), r.GetInt32(2), r.GetDouble(3)), ("$limit", limit));
        // Дни — по местному времени.
        var days = Query($"""
            SELECT CAST((h.played_at + $offset) / 86400.0 AS INTEGER) AS day, COUNT(*), SUM({Listened}) {From}
            GROUP BY day ORDER BY day
            """, r => new Day(DateTime.UnixEpoch.AddDays(r.GetInt64(0)), r.GetInt32(1), r.GetDouble(2)), ("$offset", offset));
        var dj = Query($"""
            SELECT COALESCE(t.analyzed_bpm, t.bpm), COALESCE(NULLIF(TRIM(t.camelot_key), ''), NULLIF(TRIM(t.analyzed_key), ''), NULLIF(TRIM(t.musical_key), '')), COUNT(*) {From}
            GROUP BY h.track_id
            """, r => (Bpm: D(r, 0), Key: S(r, 1), Plays: r.GetInt32(2)));
        var origins = Query($"SELECT h.origin, COUNT(*) {From} GROUP BY h.origin ORDER BY h.origin", r => new Bucket(r.GetString(0), r.GetInt32(1)));
        var transitions = Query("SELECT mode, COUNT(*) FROM playback_transitions WHERE played_at >= $since GROUP BY mode ORDER BY mode",
            r => new Bucket(r.GetString(0), r.GetInt32(1)));
        var (tempos, keys, average) = FillDJ(dj);
        return new Report
        {
            Summary = summary, TopTracks = tracks, TopArtists = artists, TopAlbums = albums, Days = days,
            Tempos = tempos, Keys = keys, AverageBpm = average, Origins = origins, Transitions = transitions,
        };
    }

    /// <summary>Темп корзинами по 10 BPM («120–129») и тональности по кругу Camelot (1A, 1B, 2A…).</summary>
    public static (List<Bucket> Tempos, List<Bucket> Keys, double? Average) FillDJ(IEnumerable<(double? Bpm, string? Key, int Plays)> rows)
    {
        var tempo = new SortedDictionary<int, int>();
        var keys = new Dictionary<string, int>();
        double sum = 0;
        var plays = 0;
        foreach (var row in rows)
        {
            if (row.Bpm is { } bpm && double.IsFinite(bpm) && bpm is >= 30 and <= 300)
            {
                var bucket = (int)Math.Round(bpm, MidpointRounding.AwayFromZero) / 10 * 10;
                tempo[bucket] = tempo.GetValueOrDefault(bucket) + row.Plays;
                sum += bpm * row.Plays;
                plays += row.Plays;
            }
            if (row.Key != null && Camelot.FromKey(row.Key) is { } camelot) keys[camelot] = keys.GetValueOrDefault(camelot) + row.Plays;
        }
        static int Number(string k) => int.TryParse(k[..^1], out var n) ? n : 0;
        return (tempo.Select(kv => new Bucket($"{kv.Key}–{kv.Key + 9}", kv.Value)).ToList(),
            keys.Keys.OrderBy(Number).ThenBy(k => k, StringComparer.Ordinal).Select(k => new Bucket(k, keys[k])).ToList(),
            plays > 0 ? sum / plays : null);
    }

    public static List<HistoryRow> History(LibraryDatabase db, StatisticsPeriod period, double? now = null)
    {
        var since = period.Start(now ?? LibraryRepository.Now()) ?? double.MinValue;
        using var cmd = db.Connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT h.played_at, t.title, t.artist, t.album, t.genre, t.duration, {Listened},
                   COALESCE(t.analyzed_bpm, t.bpm), COALESCE(NULLIF(TRIM(t.camelot_key), ''), NULLIF(TRIM(t.analyzed_key), ''), NULLIF(TRIM(t.musical_key), '')),
                   t.file_path, h.origin, h.mix_mode
            FROM play_history h JOIN tracks t ON t.id = h.track_id WHERE h.played_at >= $since
            ORDER BY h.played_at, h.rowid
            """;
        cmd.Parameters.AddWithValue("$since", since);
        using var r = cmd.ExecuteReader();
        var list = new List<HistoryRow>();
        while (r.Read())
            list.Add(new HistoryRow(r.GetDouble(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.GetDouble(5), r.GetDouble(6), r.IsDBNull(7) ? null : r.GetDouble(7),
                r.IsDBNull(8) ? null : r.GetString(8), r.GetString(9), r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11)));
        return list;
    }

    /// <summary>CSV истории (RFC 4180, UTF-8 с BOM — Excel открывает кириллицу без вопросов), как на Mac.</summary>
    public static string Csv(IEnumerable<HistoryRow> rows)
    {
        string[] header = ["played_at", "title", "artist", "album", "genre", "duration_s", "listened_s", "bpm", "camelot", "file", "origin", "mix_mode"];
        static string N(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
        var lines = new List<string> { string.Join(",", header) };
        foreach (var row in rows)
        {
            var camelot = row.Key is { } k ? Camelot.FromKey(k) ?? k : null;
            string[] fields =
            [
                DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(row.PlayedAt * 1000)).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                row.Title, row.Artist ?? "", row.Album ?? "", row.Genre ?? "", N(row.Duration), N(row.ListenedSeconds),
                row.Bpm is { } b ? N(b) : "", camelot ?? "", row.FilePath, row.Origin, row.MixMode ?? "",
            ];
            lines.Add(string.Join(",", fields.Select(Escape)));
        }
        return "﻿" + string.Join("\r\n", lines) + "\r\n";
    }

    /// <summary>Поле CSV: формулы не исполняются (=, +, -, @ в начале — с апострофом), кавычки и запятые экранируются.</summary>
    public static string Escape(string field)
    {
        var value = field;
        if (value.Length > 0 && "=+-@".Contains(value[0]) && !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) value = "'" + value;
        if (!value.Any(ch => ch is ',' or '"' or '\n' or '\r')) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
