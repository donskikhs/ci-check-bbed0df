using Donskikh.Core.Database;
using Donskikh.Core.Library;
using Donskikh.Core.Sound;

namespace Donskikh.Core.Tests;

public sealed class ReplayGainTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-rg-").FullName;
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    [Fact]
    public void ParsesTagValuesLikeMac()
    {
        Assert.Equal(-6.54, ReplayGainInfo.ParseGain("-6.54 dB"));
        Assert.Equal(1.2, ReplayGainInfo.ParseGain("+1,20 dB"));
        Assert.Equal(-3.1, ReplayGainInfo.ParseGain("−3.1"));
        Assert.Null(ReplayGainInfo.ParseGain("-99 dB"));
        Assert.Null(ReplayGainInfo.ParsePeak("0"));
        Assert.Equal(1.2, ReplayGainInfo.ParsePeak("1.2"));
        var info = ReplayGainInfo.FromPairs([("replaygain_track_gain", "-7 dB"), ("REPLAYGAIN_TRACK_GAIN", "+3 dB"), ("REPLAYGAIN_ALBUM_PEAK", "0.9")]);
        Assert.Equal(-7, info.TrackGain);
        Assert.Equal(0.9, info.AlbumPeak);
    }

    [Fact]
    public void DecisionFollowsModePreampPeakAndUntagged()
    {
        var info = new ReplayGainInfo(TrackGain: -6, TrackPeak: 0.5, AlbumGain: -4, AlbumPeak: 0.9);
        Assert.Null(ReplayGainDecision.Resolve(info, new ReplayGainSettings()));
        var track = ReplayGainDecision.Resolve(info, new ReplayGainSettings { Mode = ReplayGainMode.Track, Preamp = 3 })!;
        Assert.Equal(-3, track.GainDb, 6);
        Assert.Equal(ReplayGainSource.Track, track.Source);
        // +12 дБ поверх −6: пик 0,5 позволяет только +6,02 дБ.
        var limited = ReplayGainDecision.Resolve(info with { TrackGain = 6 }, new ReplayGainSettings { Mode = ReplayGainMode.Track, Preamp = 6 })!;
        Assert.True(limited.LimitedByPeak);
        Assert.Equal(6.0206, limited.GainDb, 3);
        var album = ReplayGainDecision.Resolve(info, new ReplayGainSettings { Mode = ReplayGainMode.Album })!;
        Assert.Equal(-4, album.GainDb);
        var noAlbum = ReplayGainDecision.Resolve(info with { AlbumGain = null }, new ReplayGainSettings { Mode = ReplayGainMode.Album })!;
        Assert.Equal(ReplayGainSource.Track, noAlbum.Source);
        var untagged = ReplayGainDecision.Resolve(null, new ReplayGainSettings { Mode = ReplayGainMode.Track, UntaggedGain = -5 })!;
        Assert.Equal((-5.0, ReplayGainSource.Untagged), (untagged.GainDb, untagged.Source));
        Assert.Equal(-12, new ReplayGainSettings { Preamp = -40 }.Sanitized().Preamp);
        Assert.Equal(ReplayGainMode.Album, ReplayGainSettings.FromJson(new ReplayGainSettings { Mode = ReplayGainMode.Album }.ToJson()).Mode);
    }

    [Theory]
    [InlineData("tone.mp3")]
    [InlineData("tone.flac")]
    [InlineData("tone-aac.m4a")]
    public void ReadsReplayGainTagsAndCalculatedFallback(string fixture)
    {
        var path = Path.Combine(_dir, fixture);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture), path);
        using (var f = TagLib.File.Create(path))
        {
            f.Tag.ReplayGainTrackGain = -7.25;
            f.Tag.ReplayGainTrackPeak = 0.95;
            f.Tag.ReplayGainAlbumGain = -6.5;
            f.Save();
        }
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        new LibraryImporter(db).ImportFolder(_dir);
        var t = repo.AllTracks().Single();
        Assert.Equal(-7.25, t.RgTrackGain!.Value, 2);
        Assert.Equal(0.95, t.RgTrackPeak!.Value, 2);
        Assert.Equal(-6.5, t.RgAlbumGain!.Value, 2);
        Assert.False(t.ReplayGainIsCalculated);
        Assert.Empty(repo.TracksNeedingLoudness(repo.AllTracks()));

        // Без тегов — рассчитанное значение; расчёт сбрасывается, если файл изменился.
        using (var f = TagLib.File.Create(path)) { f.Tag.ReplayGainTrackGain = double.NaN; f.Tag.ReplayGainAlbumGain = double.NaN; f.Tag.ReplayGainTrackPeak = double.NaN; f.Save(); }
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        new LibraryImporter(db).Scan();
        var plain = repo.AllTracks().Single();
        Assert.Null(plain.ReplayGain);
        Assert.Single(repo.TracksNeedingLoudness(repo.AllTracks()));
        repo.SetCalculatedReplayGain(plain.Id, -4.2, 0.5, null, null, null);
        var calc = repo.AllTracks().Single();
        Assert.True(calc.ReplayGainIsCalculated);
        Assert.Equal(-4.2, calc.ReplayGain!.TrackGain);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
        new LibraryImporter(db).Scan();
        Assert.Null(repo.AllTracks().Single().RgCalcTrackGain);
    }
}
