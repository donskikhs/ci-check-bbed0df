using Donskikh.Core.Database;
using Donskikh.Core.Library;

namespace Donskikh.Core.Tests;

/// <summary>Статистика прослушивания, CSV истории и горячие клавиши — правила как на Mac.</summary>
public sealed class StatisticsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-st-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private (LibraryDatabase Db, LibraryRepository Repo) Import(params string[] fixtures)
    {
        var music = Path.Combine(_dir, "music");
        Directory.CreateDirectory(music);
        foreach (var f in fixtures) File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", f), Path.Combine(music, f));
        var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        new LibraryImporter(db).ImportFolder(music);
        return (db, new LibraryRepository(db));
    }

    [Fact]
    public void SessionCountsAtHalfTrackOrFourMinutes()
    {
        Assert.Equal(60, ListeningSession.Threshold(120));
        Assert.Equal(240, ListeningSession.Threshold(3600));
        Assert.Equal(240, ListeningSession.Threshold(double.NaN));
        var s = new ListeningSession(1, 10, "manual", null);
        Assert.False(s.Advance(100)); // скачок часов — не больше 2 с за шаг
        Assert.Equal(2, s.Listened);
        Assert.False(s.Advance(2));
        Assert.True(s.Advance(1));
        Assert.True(s.IsCounted);
        Assert.False(s.Advance(1)); // засчитывается один раз
    }

    [Fact]
    public void ReportCountsPlaysOriginsAndListenedTime()
    {
        var (db, repo) = Import("tone.flac", "tone.mp3");
        using var _ = db;
        var tracks = repo.AllTracks();
        var a = tracks[0];
        var b = tracks[1];
        var h1 = repo.RecordPlay(a.Id, "manual")!.Value;
        repo.UpdateListened(h1, 30);
        repo.RecordPlay(a.Id, "automix", "crossfade", 12);
        repo.RecordPlay(b.Id, "queue", "gapless", 5);

        var report = Statistics.Make(db, StatisticsPeriod.All);
        Assert.Equal(3, report.Summary.Plays);
        Assert.Equal(2, report.Summary.DistinctTracks);
        Assert.Equal(47, report.Summary.ListenedSeconds, 3);
        Assert.Equal(a.Id, report.TopTracks[0].Id);
        Assert.Equal(2, report.TopTracks[0].Plays);
        Assert.Equal(["automix", "manual", "queue"], report.Origins.Select(o => o.Label));
        Assert.Single(report.Days);

        // Неделя назад — ничего.
        var later = LibraryRepository.Now() + 30 * 86400;
        Assert.Equal(0, Statistics.Make(db, StatisticsPeriod.Week, now: later).Summary.Plays);

        var history = Statistics.History(db, StatisticsPeriod.All);
        Assert.Equal(3, history.Count);
        Assert.Equal("gapless", history[2].MixMode);

        repo.ClearHistory(resetCounters: false);
        Assert.Equal(0, Statistics.Make(db, StatisticsPeriod.All).Summary.Plays);
    }

    [Fact]
    public void DJBucketsByTenBpmAndCamelot()
    {
        var (tempos, keys, average) = Statistics.FillDJ([(124.6, "8A", 2), (128, "Am", 1), (95, "3B", 1), (null, null, 5), (500, "zz", 1)]);
        Assert.Equal(["90–99", "120–129"], tempos.Select(t => t.Label));
        Assert.Equal(3, tempos[1].Plays);
        Assert.Equal(["3B", "8A"], keys.Select(k => k.Label));
        Assert.Equal(3, keys[1].Plays); // Am = 8A
        Assert.Equal((124.6 * 2 + 128 + 95) / 4, average!.Value, 6);
    }

    [Fact]
    public void CsvIsExcelSafe()
    {
        Assert.Equal("'=SUM(A1)", Statistics.Escape("=SUM(A1)"));
        Assert.Equal("-5", Statistics.Escape("-5"));
        Assert.Equal("\"a, \"\"b\"\"\"", Statistics.Escape("a, \"b\""));
        var csv = Statistics.Csv([new Statistics.HistoryRow(0, "Песня", null, null, null, 61, 30, 120, "Am", "C:\\m.mp3", "manual", null)]);
        Assert.StartsWith("\uFEFFplayed_at,", csv);
        Assert.Contains("1970-01-01T00:00:00Z,Песня,,,,61.0,30.0,120.0,8A,C:\\m.mp3,manual,\r\n", csv);
    }

    [Fact]
    public void HotkeysAssignMovesComboAndRoundTripsJson()
    {
        var settings = new HotkeySettings();
        var combo = HotkeySettings.DefaultBindings[HotkeyAction.Next];
        var (moved, previous) = settings.Assign(combo, HotkeyAction.Mute);
        Assert.Equal(HotkeyAction.Next, previous);
        Assert.False(moved.Bindings.ContainsKey(HotkeyAction.Next));
        Assert.Equal(combo, moved.Bindings[HotkeyAction.Mute]);
        var (cleared, _) = moved.Assign(null, HotkeyAction.Mute);
        Assert.False(cleared.Bindings.ContainsKey(HotkeyAction.Mute));

        var back = HotkeySettings.FromJson((cleared with { GlobalEnabled = false }).ToJson());
        Assert.False(back.GlobalEnabled);
        Assert.Equal(cleared.Bindings.Count, back.Bindings.Count);
        Assert.Equal(cleared.Bindings[HotkeyAction.PlayPause], back.Bindings[HotkeyAction.PlayPause]);
        Assert.Equal(new HotkeySettings().Bindings.Count, HotkeySettings.FromJson("{broken").Bindings.Count);

        Assert.True(new KeyCombo("F5", HotkeyModifiers.None).IsValidGlobal);
        Assert.False(new KeyCombo("M", HotkeyModifiers.Alt | HotkeyModifiers.Shift).IsValidGlobal);
        Assert.Equal("Ctrl+Alt+→", HotkeySettings.DefaultBindings[HotkeyAction.Next].ToString());
    }
}
