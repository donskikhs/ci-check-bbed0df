using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Donskikh.Core.Playlists;

/// <summary>Поля медиатеки в правилах умного плейлиста (имена — как в JSON Mac-версии).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SmartField>))]
public enum SmartField
{
    [JsonStringEnumMemberName("title")] Title,
    [JsonStringEnumMemberName("artist")] Artist,
    [JsonStringEnumMemberName("album")] Album,
    [JsonStringEnumMemberName("albumArtist")] AlbumArtist,
    [JsonStringEnumMemberName("genre")] Genre,
    [JsonStringEnumMemberName("year")] Year,
    [JsonStringEnumMemberName("bpm")] Bpm,
    [JsonStringEnumMemberName("key")] Key,
    [JsonStringEnumMemberName("camelot")] Camelot,
    [JsonStringEnumMemberName("duration")] Duration,
    [JsonStringEnumMemberName("format")] Format,
    [JsonStringEnumMemberName("fileSize")] FileSize,
    [JsonStringEnumMemberName("bitrate")] Bitrate,
    [JsonStringEnumMemberName("sampleRate")] SampleRate,
    [JsonStringEnumMemberName("dateAdded")] DateAdded,
    [JsonStringEnumMemberName("lastPlayed")] LastPlayed,
    [JsonStringEnumMemberName("playCount")] PlayCount,
    [JsonStringEnumMemberName("rating")] Rating,
    [JsonStringEnumMemberName("replayGain")] ReplayGain,
    [JsonStringEnumMemberName("hasBPM")] HasBpm,
    [JsonStringEnumMemberName("hasKey")] HasKey,
    [JsonStringEnumMemberName("hasBeatgrid")] HasBeatgrid,
    [JsonStringEnumMemberName("beatgridConfidence")] BeatgridConfidence,
    [JsonStringEnumMemberName("folder")] Folder,
    [JsonStringEnumMemberName("comment")] Comment,
    [JsonStringEnumMemberName("composer")] Composer,
    [JsonStringEnumMemberName("grouping")] Grouping,
    [JsonStringEnumMemberName("label")] Label,
    [JsonStringEnumMemberName("remixer")] Remixer,
    [JsonStringEnumMemberName("fileName")] FileName,
    [JsonStringEnumMemberName("explicit")] Explicit,
}

[JsonConverter(typeof(JsonStringEnumConverter<SmartOperator>))]
public enum SmartOperator
{
    [JsonStringEnumMemberName("equals")] EqualTo,
    [JsonStringEnumMemberName("notEquals")] NotEqualTo,
    [JsonStringEnumMemberName("contains")] Contains,
    [JsonStringEnumMemberName("doesNotContain")] DoesNotContain,
    [JsonStringEnumMemberName("beginsWith")] BeginsWith,
    [JsonStringEnumMemberName("endsWith")] EndsWith,
    [JsonStringEnumMemberName("before")] Before,
    [JsonStringEnumMemberName("after")] After,
    [JsonStringEnumMemberName("greaterThan")] GreaterThan,
    [JsonStringEnumMemberName("greaterOrEqual")] GreaterOrEqual,
    [JsonStringEnumMemberName("lessThan")] LessThan,
    [JsonStringEnumMemberName("lessOrEqual")] LessOrEqual,
    [JsonStringEnumMemberName("between")] Between,
    [JsonStringEnumMemberName("isEmpty")] IsEmpty,
    [JsonStringEnumMemberName("isNotEmpty")] IsNotEmpty,
    [JsonStringEnumMemberName("withinLastDays")] WithinLastDays,
    [JsonStringEnumMemberName("notPlayedForDays")] NotPlayedForDays,
}

[JsonConverter(typeof(JsonStringEnumConverter<SmartGroupOperator>))]
public enum SmartGroupOperator
{
    [JsonStringEnumMemberName("all")] All,
    [JsonStringEnumMemberName("any")] Any,
    [JsonStringEnumMemberName("none")] None,
}

public sealed record SmartRule
{
    [JsonPropertyName("field")] public SmartField Field { get; init; }
    [JsonPropertyName("operator")] public SmartOperator Operator { get; init; }
    /// <summary>Значения хранятся строками (переносимый JSON); компилятор проверяет тип поля.</summary>
    [JsonPropertyName("value")] public string Value { get; init; } = "";
    [JsonPropertyName("secondValue")] public string? SecondValue { get; init; }
}

public sealed record SmartRuleGroup
{
    [JsonPropertyName("operation")] public SmartGroupOperator Operation { get; init; } = SmartGroupOperator.All;
    [JsonPropertyName("rules")] public List<SmartRule> Rules { get; init; } = [];
    [JsonPropertyName("groups")] public List<SmartRuleGroup> Groups { get; init; } = [];
}

/// <summary>Правила умного плейлиста — JSON 1:1 с <c>SmartPlaylistDefinition</c> Mac-версии.</summary>
public sealed record SmartPlaylistDefinition
{
    [JsonPropertyName("root")] public SmartRuleGroup Root { get; init; } = new();
    [JsonPropertyName("sortField")] public SmartField? SortField { get; init; }
    [JsonPropertyName("descending")] public bool Descending { get; init; }
    [JsonPropertyName("limit")] public int? Limit { get; init; }

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static SmartPlaylistDefinition FromJson(string json) =>
        JsonSerializer.Deserialize<SmartPlaylistDefinition>(json, Options) ?? new SmartPlaylistDefinition();
}

/// <summary>
/// Правила → SQL (перенос <c>SmartPlaylistSQL</c>). Только закрытый набор полей и операторов,
/// значения пользователя — всегда параметры. Текст сравнивается через <c>sonora_fold</c> (без регистра и диакритики).
/// </summary>
public sealed record SmartPlaylistSql(string Predicate, IReadOnlyList<object> Parameters, string? OrderBy, int? Limit)
{
    public sealed class InvalidRuleException(string message) : Exception(message);

    public static SmartPlaylistSql Compile(SmartPlaylistDefinition definition)
    {
        var parameters = new List<object>();
        var predicate = CompileGroup(definition.Root, parameters);
        string? orderBy = definition.SortField is { } f ? $"{Column(f)} {(definition.Descending ? "DESC" : "ASC")}" : null;
        int? limit = definition.Limit is { } l ? Math.Clamp(l, 0, 1_000_000) : null;
        return new SmartPlaylistSql(predicate.Length == 0 ? "1" : predicate, parameters, orderBy, limit);
    }

    private static string CompileGroup(SmartRuleGroup group, List<object> parameters)
    {
        var parts = new List<string>();
        foreach (var rule in group.Rules) parts.Add(CompileRule(rule, parameters));
        foreach (var child in group.Groups)
        {
            var nested = CompileGroup(child, parameters);
            if (nested.Length > 0) parts.Add($"({nested})");
        }
        var expression = string.Join(group.Operation == SmartGroupOperator.All ? " AND " : " OR ", parts);
        if (group.Operation == SmartGroupOperator.None) return expression.Length == 0 ? "1" : $"NOT ({expression})";
        return expression;
    }

    private static string CompileRule(SmartRule rule, List<object> p)
    {
        var column = Column(rule.Field);
        // Рейтинг: «без оценки» — NULL или 0; числовые сравнения — по COALESCE(rating, 0), иначе «Рейтинг = 0»
        // и «< 3» не видели треков без оценки (как на Mac 1.1.8–1.1.9).
        if (rule.Field == SmartField.Rating)
        {
            if (rule.Operator == SmartOperator.IsEmpty) return "(t.rating IS NULL OR t.rating = 0)";
            if (rule.Operator == SmartOperator.IsNotEmpty) return "(t.rating IS NOT NULL AND t.rating <> 0)";
            column = "COALESCE(t.rating, 0)";
        }
        switch (rule.Operator)
        {
            case SmartOperator.IsEmpty: return $"({column} IS NULL OR TRIM(CAST({column} AS TEXT)) = '')";
            case SmartOperator.IsNotEmpty: return $"({column} IS NOT NULL AND TRIM(CAST({column} AS TEXT)) <> '')";
            case SmartOperator.Contains:
                p.Add(Like(rule.Value, "%", "%"));
                return $"sonora_fold(CAST({column} AS TEXT)) LIKE sonora_fold(?) ESCAPE '\\'";
            case SmartOperator.DoesNotContain:
                p.Add(Like(rule.Value, "%", "%"));
                return $"({column} IS NULL OR sonora_fold(CAST({column} AS TEXT)) NOT LIKE sonora_fold(?) ESCAPE '\\')";
            case SmartOperator.BeginsWith:
                p.Add(Like(rule.Value, "", "%"));
                return $"sonora_fold(CAST({column} AS TEXT)) LIKE sonora_fold(?) ESCAPE '\\'";
            case SmartOperator.EndsWith:
                p.Add(Like(rule.Value, "%", ""));
                return $"sonora_fold(CAST({column} AS TEXT)) LIKE sonora_fold(?) ESCAPE '\\'";
            case SmartOperator.Between:
                if (rule.SecondValue is not { } second) throw new InvalidRuleException("Для «между» нужны два значения");
                p.Add(Value(rule.Value, rule.Field));
                p.Add(Value(second, rule.Field));
                return $"{column} BETWEEN ? AND ?";
            case SmartOperator.WithinLastDays:
                if (rule.Field is not (SmartField.DateAdded or SmartField.LastPlayed) || !long.TryParse(rule.Value, out var days) || days < 0)
                    throw new InvalidRuleException("«За последние дни» — только для даты добавления и прослушивания");
                p.Add(days);
                return $"{column} >= (strftime('%s','now') - ? * 86400)";
            case SmartOperator.NotPlayedForDays:
                if (rule.Field != SmartField.LastPlayed || !long.TryParse(rule.Value, out var idle) || idle < 0)
                    throw new InvalidRuleException("«Не играл дней» — только для последнего прослушивания");
                p.Add(idle);
                return $"({column} IS NULL OR {column} < (strftime('%s','now') - ? * 86400))";
            default:
            {
                var op = rule.Operator switch
                {
                    SmartOperator.EqualTo => "=", SmartOperator.NotEqualTo => "<>", SmartOperator.GreaterThan => ">",
                    SmartOperator.GreaterOrEqual => ">=", SmartOperator.LessThan => "<", SmartOperator.LessOrEqual => "<=",
                    SmartOperator.Before => "<", SmartOperator.After => ">",
                    _ => throw new InvalidRuleException($"Неизвестное условие {rule.Operator}"),
                };
                var text = rule.Operator is SmartOperator.EqualTo or SmartOperator.NotEqualTo && IsTextField(rule.Field);
                var lhs = text ? $"sonora_fold({column})" : column;
                var rhs = text ? "sonora_fold(?)" : "?";
                p.Add(Value(rule.Value, rule.Field));
                return rule.Operator == SmartOperator.NotEqualTo ? $"({column} IS NULL OR {lhs} {op} {rhs})" : $"{lhs} {op} {rhs}";
            }
        }
    }

    private static string Like(string value, string prefix, string suffix) =>
        prefix + value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + suffix;

    private static bool IsTextField(SmartField f) => f is SmartField.Title or SmartField.Artist or SmartField.Album
        or SmartField.AlbumArtist or SmartField.Genre or SmartField.Comment or SmartField.Composer or SmartField.Grouping
        or SmartField.Label or SmartField.Remixer or SmartField.FileName;

    private static object Value(string raw, SmartField field)
    {
        switch (field)
        {
            case SmartField.Bpm or SmartField.Duration or SmartField.FileSize or SmartField.DateAdded or SmartField.LastPlayed
                or SmartField.ReplayGain or SmartField.BeatgridConfidence or SmartField.Bitrate or SmartField.SampleRate:
                if (double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)) return d;
                throw new InvalidRuleException($"Нужно число: «{raw}»");
            case SmartField.Year or SmartField.PlayCount or SmartField.Rating or SmartField.Folder:
                if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n;
                throw new InvalidRuleException($"Нужно целое число: «{raw}»");
            case SmartField.HasBpm or SmartField.HasKey or SmartField.HasBeatgrid or SmartField.Explicit:
                return raw.ToLowerInvariant() switch
                {
                    "true" or "1" => 1L,
                    "false" or "0" => 0L,
                    _ => throw new InvalidRuleException($"Нужно «да» или «нет»: «{raw}»"),
                };
            default:
                return raw;
        }
    }

    public static string Column(SmartField field) => field switch
    {
        SmartField.Title => "t.title", SmartField.Artist => "t.artist", SmartField.Album => "t.album",
        SmartField.AlbumArtist => "t.album_artist", SmartField.Genre => "t.genre", SmartField.Year => "t.year",
        SmartField.Bpm => "t.bpm", SmartField.Key => "t.musical_key", SmartField.Camelot => "t.camelot_key",
        SmartField.Duration => "t.duration", SmartField.Format => "t.format", SmartField.FileSize => "t.file_size",
        SmartField.Bitrate => "t.bitrate", SmartField.SampleRate => "t.sample_rate", SmartField.DateAdded => "t.date_added",
        SmartField.LastPlayed => "t.last_played", SmartField.PlayCount => "t.play_count", SmartField.Rating => "t.rating",
        SmartField.ReplayGain => "COALESCE(t.rg_track_gain, t.rg_calc_track_gain)",
        SmartField.HasBpm => "(t.bpm IS NOT NULL AND t.bpm > 0)",
        SmartField.HasKey => "(t.musical_key IS NOT NULL AND TRIM(t.musical_key) <> '')",
        SmartField.HasBeatgrid => "(t.analyzed_at IS NOT NULL)", SmartField.BeatgridConfidence => "t.grid_confidence",
        SmartField.Folder => "t.folder_id", SmartField.Comment => "t.comment", SmartField.Composer => "t.composer",
        SmartField.Grouping => "t.grouping", SmartField.Label => "t.label", SmartField.Remixer => "t.remixer",
        SmartField.Explicit => "COALESCE(t.explicit, 0)",
        // Имя файла без папок: на Windows и Mac — своя функция (разделители «\» и «/»).
        SmartField.FileName => "sonora_filename(t.file_path)",
        _ => throw new InvalidRuleException($"Поле {field} не поддерживается"),
    };
}
