using Donskikh.Core.Database;
using Donskikh.Core.Library;
using Donskikh.Core.Models;
using Donskikh.Core.Sound;

namespace Donskikh.Core.Tests;

/// <summary>Правила оценки, подписи колонки и запись итога — перенос SpectralQuality116Tests и QualityCheck116Tests (Mac 1.1.17).</summary>
public sealed class SpectralQualityTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-quality-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private static readonly QualityResult Suspicious = new(QualityVerdict.Suspicious, 16_100, 128);
    private static readonly QualityResult Genuine = new(QualityVerdict.Genuine, 20_300, 320);

    // ── Правила ───────────────────────────────────────────────────────────────

    /// <summary>Ровный спектр −30 дБ до среза и −90 дБ выше него.</summary>
    private static QualitySpectrum Cliff(double cutoff, double rate = 44_100, int loud = 100, double above = -90)
    {
        var levels = new double[(int)(rate / 2 / 100)];
        for (var i = 0; i < levels.Length; i++) levels[i] = (i + 1) * 100 <= cutoff ? -30 : above;
        return new QualitySpectrum(rate, 100, levels, loud);
    }

    [Theory]
    [InlineData(14_999, 96)]
    [InlineData(15_000, 128)]
    [InlineData(16_500, 128)]
    [InlineData(17_200, 160)]
    [InlineData(17_600, 160)]
    [InlineData(18_200, 192)]
    [InlineData(18_900, 192)]
    [InlineData(19_299, 192)]
    [InlineData(19_300, 224)]
    [InlineData(19_450, 224)]
    [InlineData(19_600, 256)]
    [InlineData(19_700, 256)]
    [InlineData(19_800, 320)]
    [InlineData(20_200, 320)]
    public void BitrateTable(double cutoff, int kbps) => Assert.Equal(kbps, SpectralQuality.EstimatedKbps(cutoff));

    [Fact]
    public void CutoffIsTheUpperEdgeOfTheCliff()
    {
        foreach (var cut in new[] { 8_500.0, 16_000, 18_800, 19_900, 21_000 }) Assert.Equal(cut, SpectralQuality.Cutoff(Cliff(cut)));
        Assert.Null(SpectralQuality.Cutoff(Cliff(22_000)));                 // обрыв у самого края — фильтр, а не кодировщик
        Assert.Null(SpectralQuality.Cutoff(Cliff(16_000, above: -57)));     // перепад 27 дБ — ещё не обрыв
        Assert.NotNull(SpectralQuality.Cutoff(Cliff(16_000, above: -58)));  // 28 дБ — обрыв
        Assert.Null(SpectralQuality.Cutoff(Cliff(8_000, rate: 16_000)));    // файл с низкой частотой: искать негде
        // Плавный спад (2 дБ на килогерц) — настоящая запись.
        var slope = new QualitySpectrum(44_100, 100, Enumerable.Range(0, 220).Select(i => -20 - i * 0.2).ToArray(), 100);
        Assert.Null(SpectralQuality.Cutoff(slope));
    }

    [Fact]
    public void VerdictComparesCutoffWithDeclaredQuality()
    {
        QualityVerdict Lossy(double cut, int? declared) => SpectralQuality.Evaluate(Cliff(cut), false, declared).Verdict;
        Assert.Equal(new QualityResult(QualityVerdict.Suspicious, 16_000, 128), SpectralQuality.Evaluate(Cliff(16_000), false, 320));
        Assert.Equal(QualityVerdict.Suspicious, Lossy(16_000, 192));  // 128 + 64
        Assert.Equal(QualityVerdict.Genuine, Lossy(16_000, 191));
        Assert.Equal(QualityVerdict.Genuine, Lossy(16_000, 128));     // 128 и есть 128
        Assert.Equal(QualityVerdict.Genuine, Lossy(16_000, null));    // заявленного нет — сравнивать не с чем
        Assert.Equal(QualityVerdict.Genuine, Lossy(16_000, 0));
        Assert.Equal(QualityVerdict.Suspicious, Lossy(19_200, 320));
        Assert.Equal(QualityVerdict.Genuine, Lossy(19_300, 320));     // ступень 224 решения не меняет
        Assert.Equal(QualityVerdict.Suspicious, SpectralQuality.Evaluate(Cliff(20_400), true, 900).Verdict);
        Assert.Equal(QualityVerdict.Genuine, SpectralQuality.Evaluate(Cliff(20_500), true, 900).Verdict);
        Assert.Equal(new QualityResult(QualityVerdict.Genuine), SpectralQuality.Evaluate(Cliff(22_050), true, null));
    }

    [Fact]
    public void QuietAndDarkAreUnknown()
    {
        Assert.Equal(new QualityResult(QualityVerdict.Unknown), SpectralQuality.Evaluate(Cliff(16_000, loud: 19), false, 320));
        Assert.Equal(QualityUnknownReason.TooQuietOrShort, SpectralQuality.UnknownReason(Cliff(16_000, loud: 19)));
        Assert.Equal(QualityVerdict.Suspicious, SpectralQuality.Evaluate(Cliff(16_000, loud: 20), false, 320).Verdict);
        var dark = Cliff(9_000, above: -91); // верхи на 61 дБ тише середины
        Assert.Equal(QualityVerdict.Unknown, SpectralQuality.Evaluate(dark, false, 320).Verdict);
        Assert.Equal(QualityUnknownReason.NoHighFrequencies, SpectralQuality.UnknownReason(dark));
    }

    [Fact]
    public void SegmentPlanTakesTheMiddle()
    {
        var plan = SpectralQuality.SegmentPlan(60);
        Assert.Equal(6, plan.Count);
        Assert.Equal(9, plan[0].Start, 3);
        Assert.Equal(51, plan[^1].Start + plan[^1].Length, 3);
        Assert.All(plan, p => Assert.Equal(6, p.Length));
        for (var i = 1; i < plan.Count; i++) Assert.True(plan[i].Start >= plan[i - 1].Start + plan[i - 1].Length - 1e-9, "без наложения");
        Assert.Equal([(0.0, 30.0)], SpectralQuality.SegmentPlan(30));
        Assert.Equal([(0.0, 36.0)], SpectralQuality.SegmentPlan(0));
        Assert.Equal([(0.0, 36.0)], SpectralQuality.SegmentPlan(double.NaN));
    }

    [Fact]
    public void LosslessFormats()
    {
        foreach (var f in new[] { "FLAC", "WAV", "AIFF", "ALAC", "W64", "flac", "APE", "WV" }) Assert.True(SpectralQuality.IsLossless(f), f);
        foreach (var f in new[] { "MP3", "AAC", "M4A", "OGG", "OPUS", "WMA", "", null }) Assert.False(SpectralQuality.IsLossless(f), f);
    }

    // ── Подписи и сортировка ──────────────────────────────────────────────────

    private static Track Row(QualityResult? quality, string format = "MP3", int? bitrate = 320_000) =>
        new() { FilePath = "/x", Title = "x", Format = format, Bitrate = bitrate, Quality = quality };

    [Fact]
    public void LabelsAndHelp()
    {
        Assert.Equal("", Row(null).QualityText);
        Assert.Equal("?", Row(new(QualityVerdict.Unknown)).QualityText);
        Assert.Equal("Полный спектр ✓", Row(new(QualityVerdict.Genuine)).QualityText);
        Assert.Equal("✓ 320 · 20,3 кГц", Row(Genuine).QualityText);
        Assert.Equal("✓ 192 · 18,9 кГц", Row(new(QualityVerdict.Genuine, 18_900, 192)).QualityText);
        Assert.Equal("≈128 · 16,1 кГц (подозрительно)", Row(Suspicious).QualityText);
        Assert.Equal("Без потерь ✓", Row(Genuine, "FLAC").QualityText);
        Assert.Equal("≈128 (подозрительно)", Row(new(QualityVerdict.Suspicious, null, 128)).QualityText);
        Assert.Equal("Подозрительно", Row(new(QualityVerdict.Suspicious)).QualityText);

        Assert.Equal("", QualityDisplay.Help(Row(null)));
        Assert.Contains("16,1 кГц — как у MP3 ≈128 кбит/с, а заявлено 320 кбит/с", QualityDisplay.Help(Row(Suspicious)));
        Assert.Contains("файл без потерь, вероятно, сделан из MP3/AAC ≈128", QualityDisplay.Help(Row(Suspicious, "WAV", 1_411_000)));
        Assert.Equal("Срез спектра ниже заявленного качества.", QualityDisplay.Help(Row(Suspicious, bitrate: null)));
    }

    /// <summary>Записано до 1.1.17, когда ступени 224 ещё не было: оценка берётся по частоте среза, а не из базы.</summary>
    [Fact]
    public void OldRecordsUseTheNewTable()
    {
        var older = Row(new(QualityVerdict.Genuine, 19_450, 256));
        Assert.Equal("✓ 224 · 19,5 кГц", older.QualityText);
        Assert.Contains("224", QualityDisplay.Help(older));
        Assert.True(older.QualityKey < Row(new(QualityVerdict.Genuine, 19_700, 256)).QualityKey);
    }

    [Fact]
    public void SortPutsSuspiciousFirstAndUncheckedLast()
    {
        var expected = new QualityResult?[]
        {
            new(QualityVerdict.Suspicious, 14_000, 96), Suspicious, new(QualityVerdict.Genuine, 18_900, 192), Genuine,
            new(QualityVerdict.Genuine), new(QualityVerdict.Unknown), null,
        };
        Assert.Equal(expected, expected.Reverse().OrderBy(QualityDisplay.SortKey));
    }

    // ── Медиатека ─────────────────────────────────────────────────────────────

    private (LibraryDatabase Db, LibraryRepository Repo, string Music) Import()
    {
        var music = Path.Combine(_dir, "music");
        Directory.CreateDirectory(music);
        foreach (var f in new[] { "tone.flac", "tone.mp3" }) File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", f), Path.Combine(music, f));
        var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        new LibraryImporter(db).ImportFolder(music);
        return (db, new LibraryRepository(db), music);
    }

    [Fact]
    public void SavesAndReadsBack()
    {
        var (db, repo, _) = Import();
        using var _d = db;
        var tracks = repo.AllTracks();
        Assert.All(tracks, t => Assert.Null(t.Quality));
        Assert.True(repo.SaveQuality(tracks[0], Suspicious, at: 1_800_000_000));
        Assert.True(repo.SaveQuality(tracks[1], new(QualityVerdict.Genuine)));
        Assert.False(repo.SaveQuality(tracks[0] with { Id = 999_999 }, Genuine));
        Assert.Equal(Suspicious, repo.TrackById(tracks[0].Id)!.Quality);
        Assert.Equal(1_800_000_000, repo.TrackById(tracks[0].Id)!.QualityCheckedAt);
        Assert.Equal(new QualityResult(QualityVerdict.Genuine), repo.TracksByIds([tracks[1].Id])[0].Quality);

        // Неизвестный вид итога из будущей версии — «не проверялся», а не сбой чтения медиатеки.
        using var cmd = db.Connection.CreateCommand();
        cmd.CommandText = "UPDATE tracks SET quality_verdict = 9";
        cmd.ExecuteNonQuery();
        Assert.All(repo.AllTracks(), t => Assert.Null(t.Quality));
    }

    [Fact]
    public void ResultOfAnotherSourceIsNotSaved()
    {
        var (db, repo, _) = Import();
        using var _d = db;
        var read = repo.AllTracks()[0];
        Assert.False(repo.SaveQuality(read with { FileModified = read.FileModified + 1 }, Genuine));
        Assert.False(repo.SaveQuality(read with { FilePath = read.FilePath + "x" }, Genuine));
        Assert.False(repo.SaveQuality(read with { CueStart = 5 }, Genuine));
        Assert.Null(repo.TrackById(read.Id)!.Quality);
        Assert.True(repo.SaveQuality(read, Genuine)); // контроль
    }

    /// <summary>Перечитали теги неизменённого файла — итог остаётся; файл заменили или сместился отрезок CUE — сбрасывается.</summary>
    [Fact]
    public void ReplacedFileDropsTheResult()
    {
        var (db, repo, music) = Import();
        using var _d = db;
        var track = repo.AllTracks().Single(t => t.Format == "MP3");
        repo.SaveQuality(track, Genuine);
        repo.UpsertTrack(track with { Title = "Новое название" });
        Assert.Equal(Genuine, repo.TrackById(track.Id)!.Quality);

        repo.UpsertTrack(track with { CueStart = 10 });
        Assert.Null(repo.TrackById(track.Id)!.Quality);
        Assert.Null(repo.TrackById(track.Id)!.QualityCheckedAt);
        repo.UpsertTrack(track);
        repo.SaveQuality(track, Genuine);

        // Настоящая замена файла и проверка папки.
        var path = Path.Combine(music, "tone.mp3");
        File.AppendAllBytes(path, new byte[4096]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        new LibraryImporter(db).Scan();
        Assert.Null(repo.TrackById(track.Id)!.Quality);
    }
}
