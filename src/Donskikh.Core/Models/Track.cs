namespace Donskikh.Core.Models;

/// <summary>
/// Трек медиатеки. Поля и единицы — как в таблице <c>tracks</c> macOS-версии
/// (даты — секунды Unix-эпохи, длительность — секунды).
/// </summary>
public sealed record Track
{
    public long Id { get; init; }
    public required string FilePath { get; init; }
    public long? FolderId { get; init; }
    public required string Title { get; init; }
    public string? Artist { get; init; }
    public string? Album { get; init; }
    public string? AlbumArtist { get; init; }
    public string? Genre { get; init; }
    public int? Year { get; init; }
    public int? TrackNumber { get; init; }
    public int? DiscNumber { get; init; }
    public double Duration { get; init; }
    public int? Bitrate { get; init; }
    public int? SampleRate { get; init; }
    public int? Channels { get; init; }
    /// <summary>Отображаемое имя формата: MP3, FLAC, ALAC, AAC, WAV, AIFF, M4A, CAF.</summary>
    public required string Format { get; init; }
    public long FileSize { get; init; }
    public double? Bpm { get; init; }
    public string? MusicalKey { get; init; }
    public string? CamelotKey { get; init; }
    public bool IsFavorite { get; init; }
    public bool IsMissing { get; init; }
    public double DateAdded { get; init; }
    public double? FileModified { get; init; }
    public int PlayCount { get; init; }
    public double? LastPlayed { get; init; }
    public double? DateModified { get; init; }
    public string? ArtworkPath { get; init; }

    /// <summary>Рейтинг 0–5 звёзд (в базе 0 хранится как NULL, как на Mac).</summary>
    public int Rating { get; init; }
    public string? Comment { get; init; }
    public string? Composer { get; init; }
    public string? Grouping { get; init; }
    public string? Label { get; init; }
    public string? Remixer { get; init; }
    /// <summary>Код записи ISRC из тегов или CUE, уже проверенный (<see cref="Models.Isrc.Normalize"/>); null — кода нет.</summary>
    public string? Isrc { get; init; }

    // ReplayGain (миграции 009–010): из тегов и рассчитанный плеером (EBU R128) для треков без тегов.
    public double? RgTrackGain { get; init; }
    public double? RgTrackPeak { get; init; }
    public double? RgAlbumGain { get; init; }
    public double? RgAlbumPeak { get; init; }
    public double? RgCalcTrackGain { get; init; }
    public double? RgCalcTrackPeak { get; init; }
    public double? RgCalcAlbumGain { get; init; }
    public double? RgCalcAlbumPeak { get; init; }
    public string? RgCalcError { get; init; }

    /// <summary>ReplayGain для воспроизведения: теги, а если их нет — рассчитанный (как на Mac).</summary>
    public Sound.ReplayGainInfo? ReplayGain =>
        RgTrackGain != null || RgAlbumGain != null ? new(RgTrackGain, RgTrackPeak, RgAlbumGain, RgAlbumPeak)
        : RgCalcTrackGain != null ? new(RgCalcTrackGain, RgCalcTrackPeak, RgCalcAlbumGain, RgCalcAlbumPeak) : null;
    public bool ReplayGainIsCalculated => RgTrackGain == null && RgAlbumGain == null && RgCalcTrackGain != null;
    public string ReplayGainText => ReplayGain?.TrackGain is { } g
        ? (g >= 0 ? "+" : "") + g.ToString("0.0", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) + Localizer.T(" дБ") + (ReplayGainIsCalculated ? "*" : "")
        : "";

    /// <summary>Границы воспроизведения (миграция 013), секунды от начала трека: тишину в начале и конце можно не играть.</summary>
    public double? PlayStart { get; init; }
    public double? PlayEnd { get; init; }

    // Трек из образа CUE (миграция 015): запись «образ#cueNN», звук — отрезок файла MediaPath.
    public string? MediaPath { get; init; }
    public string? CuePath { get; init; }
    public double? CueStart { get; init; }
    public double? CueEnd { get; init; }
    public bool IsCueTrack => CuePath != null && MediaPath != null;
    /// <summary>Файл, который звучит: у трека CUE — образ, у обычного — сам файл.</summary>
    public string AudioPath => MediaPath ?? FilePath;

    // Результаты анализа (миграции 002–005).
    public double? AnalyzedBpm { get; init; }
    public string? AnalyzedKey { get; init; }
    public double? BeatOffset { get; init; }
    public double? GridConfidence { get; init; }
    /// <summary>Начало и конец звучания (без тишины по краям), секунды — найдены анализом.</summary>
    public double? CueIn { get; init; }
    public double? CueOut { get; init; }
    /// <summary>Средняя громкость (RMS, dBFS) по анализу.</summary>
    public double? Loudness { get; init; }
    public double? AnalyzedAt { get; init; }
    public double? AnalysisFailedAt { get; init; }
    public string? AnalysisError { get; init; }
    public bool IsAnalyzed => AnalyzedAt != null;
    /// <summary>Сетка Serato из тега (BeatGrid): темп и первая доля, если сетка постоянная.</summary>
    public double? SeratoBpm { get; init; }
    public double? SeratoFirstBeat { get; init; }
    /// <summary>Строение трека для автосведения (такты, фразы, вступление, «дроп»); null — ещё не считалось.</summary>
    public Mixing.MixStructure? MixStructure { get; init; }

    /// <summary>Итог проверки качества по спектру (миграция 025); null — не проверялся.</summary>
    public Sound.QualityResult? Quality { get; init; }
    public double? QualityCheckedAt { get; init; }
    public bool IsLosslessFormat => Sound.SpectralQuality.IsLossless(Format);
    /// <summary>Заявленный битрейт, кбит/с (в базе Windows-версии — бит/с).</summary>
    public int? DeclaredKbps => Bitrate is > 0 and var bps ? (int)Math.Round(bps / 1000.0) : null;
    public string QualityText => Sound.QualityDisplay.Label(this);
    public int QualityKey => Sound.QualityDisplay.SortKey(Quality);

    /// <summary>
    /// Анализ для автосведения (как <c>StoredAnalysis</c> на Mac): есть, только если трек проанализирован;
    /// темп и сетка — с учётом «доверять темпу из тегов» (<see cref="Mixing.TagTempoPolicy"/>).
    /// </summary>
    public Mixing.StoredAnalysis? Analysis
    {
        get
        {
            if (AnalyzedAt == null) return null;
            var grid = Mixing.TagTempoPolicy.Grid(AnalyzedBpm, BeatOffset, Bpm,
                SeratoBpm is { } sb && SeratoFirstBeat is { } sf ? (sb, sf) : null, GridConfidence);
            return new Mixing.StoredAnalysis(grid.Bpm, AnalyzedKey, grid.Offset, CueIn ?? 0, CueOut ?? 0, Loudness ?? 0, grid.Confidence)
            {
                Structure = MixStructure,
            };
        }
    }

    /// <summary>Темп для сведения: найденный анализом (с ним согласована сетка), иначе из тега.</summary>
    public double? MixTempo => Analysis?.Bpm ?? Bpm;

    /// <summary>Название для показа: из тега или из имени файла (по настройке или если тег не прочитать).</summary>
    public string DisplayTitle => !IsCueTrack && (TrackNaming.UsesFileName || TrackNaming.IsUnreadable(Title))
        ? TrackNaming.Parse(Path.GetFileName(FilePath)).Title : Title;

    /// <summary>Исполнитель для показа; неизвестен — пусто (просьба e8d84a: «Неизвестный исполнитель» в каждой строке мешает).</summary>
    public string DisplayArtist
    {
        get
        {
            var tag = Artist ?? AlbumArtist;
            var broken = TrackNaming.IsUnreadable(tag);
            return (!IsCueTrack && (broken || TrackNaming.UsesFileName) ? TrackNaming.Parse(Path.GetFileName(FilePath)).Artist : null)
                ?? (broken ? "" : tag ?? "");
        }
    }

    /// <summary>«Исполнитель · остальное» без лишней точки, когда исполнитель неизвестен.</summary>
    public string WithArtist(string rest, string separator = " · ") => DisplayArtist is { Length: > 0 } a ? a + separator + rest : rest;
    public string DisplayAlbum => Album ?? Localizer.T("Без альбома");
    /// <summary>Тональность для показа: Camelot, если известен, иначе исходная запись тега.</summary>
    public string DisplayKey => CamelotKey ?? MusicalKey ?? "";
    /// <summary>Темп для сведения: найденный анализом, иначе из тега.</summary>
    public double? MixBpm => AnalyzedBpm ?? Bpm;

    /// <summary>Файл на месте, но звука в нём нет или он не открывается: длина неизвестна и анализ не смог его прочитать.</summary>
    public bool IsUnreadable => !IsMissing && Duration <= 0 && AnalyzedAt == null && AnalysisError != null;

    public string DurationText
    {
        get
        {
            if (IsUnreadable) return Localizer.T("ошибка");
            if (!(Duration > 0)) return "—"; // длина ещё не известна: «0:00» выглядело как обычный трек (видео 27.12)
            var t = TimeSpan.FromSeconds(Math.Max(0, Duration));
            return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
        }
    }

    public string RatingText => Rating > 0 ? new string('★', Rating) + new string('☆', 5 - Rating) : "";
    public string FavoriteText => IsFavorite ? "♥" : "";
    public string PlayCountText => PlayCount > 0 ? PlayCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
    public string YearText => Year is > 0 ? Year.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
    public string BitrateText => Bitrate is > 0 ? Localizer.F("{0} кбит/с", Bitrate.Value / 1000) : "";
    public string SampleRateText => SampleRate is > 0 ? Localizer.F("{0:0.#} кГц", SampleRate.Value / 1000.0) : "";
    public string DateAddedText => DateTimeOffset.FromUnixTimeMilliseconds((long)(DateAdded * 1000)).LocalDateTime.ToString("dd.MM.yyyy");
    public string LastPlayedText => LastPlayed is { } t
        ? DateTimeOffset.FromUnixTimeMilliseconds((long)(t * 1000)).LocalDateTime.ToString("dd.MM.yyyy HH:mm") : "";
    public string FileName => System.IO.Path.GetFileName(FilePath);
    public string FolderText => System.IO.Path.GetDirectoryName(FilePath) ?? "";
    public string SizeText => FileSize > 0 ? Localizer.F("{0:0.0} МБ", FileSize / 1048576.0) : "";

    public string BpmText => Bpm is > 0 ? Bpm.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) : "";
}
