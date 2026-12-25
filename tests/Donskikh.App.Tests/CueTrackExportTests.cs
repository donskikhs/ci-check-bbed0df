using Donskikh.Core.Models;

namespace Donskikh.App.Tests;

/// <summary>Трек из CUE наружу — отрезок во временном WAV (как <c>TrackFileExport</c> на Mac).</summary>
public sealed class CueTrackExportTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cue-export-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static void WriteMonoWav(string path, double seconds, int rate = 44100)
    {
        var frames = (int)(rate * seconds);
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8); w.Write(36 + frames * 2); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(frames * 2);
        for (var i = 0; i < frames; i++) w.Write((short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 8000));
    }

    [Fact]
    public void CueTrackBecomesWavOfItsSegmentWithReadableName()
    {
        var image = Path.Combine(_dir, "Альбом.wav");
        WriteMonoWav(image, 6);
        var track = new Track
        {
            Id = 1, FilePath = image + "#cue02", MediaPath = image, CuePath = Path.Combine(_dir, "Альбом.cue"),
            CueStart = 1.0, CueEnd = 2.5, Title = "Песня: «вторая»?", Artist = "Исполнитель", Format = "WAV",
        };
        var path = CueTrackExport.Export(track, _dir, TestContext.Current.CancellationToken);
        Assert.Equal("Исполнитель - Песня_ «вторая»_.wav", Path.GetFileName(path));
        var dataBytes = new FileInfo(path).Length - 44;
        Assert.InRange(dataBytes / 2.0 / 44100, 1.49, 1.51);                     // 1,5 с — отрезок, а не весь образ
        var again = CueTrackExport.Export(track, _dir, TestContext.Current.CancellationToken);
        Assert.NotEqual(Path.GetDirectoryName(path), Path.GetDirectoryName(again)); // каждый перенос — в своей папке
        Assert.Throws<ArgumentException>(() => CueTrackExport.Export(track with { CuePath = null }, _dir, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void OldDragCopiesAreRemoved()
    {
        var old = Directory.CreateDirectory(Path.Combine(_dir, "old")).FullName;
        var fresh = Directory.CreateDirectory(Path.Combine(_dir, "fresh")).FullName;
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        CueTrackExport.CleanOld(_dir);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(fresh));
    }
}

/// <summary>W6 (14.12), P3: перенос наружу больших выделений — сверх пределов и пропавшие не теряются молча.</summary>
public sealed class DragOutPlanTests
{
    private static Track Plain(int i, bool missing = false) =>
        new() { Id = i, FilePath = $"/m/{i}.mp3", Title = $"{i}", Format = "MP3", IsMissing = missing };
    private static Track Cue(int i) =>
        new() { Id = 10_000 + i, FilePath = $"/m/img.flac#cue{i % 100:00}", Title = $"c{i}", Format = "FLAC", CuePath = "/m/img.cue", MediaPath = "/m/img.flac" };

    [Theory]
    [InlineData(19, 19, 0)]
    [InlineData(20, 20, 0)]
    [InlineData(21, 20, 1)]
    public void CueLimit(int selected, int prepared, int over)
    {
        var plan = DragOutPlan.Make(Enumerable.Range(1, selected).Select(Cue).ToList());
        Assert.Equal(prepared, plan.Cue.Count);
        Assert.Equal(over, plan.OverCueLimit);
        var note = plan.Summary(plan.Cue.Count, 0);
        if (over == 0) Assert.Null(note);
        else Assert.Equal($"Для переноса подготовлено 20 из 21: 1 сверх предела 20 треков CUE", note);
    }

    [Theory]
    [InlineData(199, 0)]
    [InlineData(200, 0)]
    [InlineData(201, 1)]
    public void FileLimit(int selected, int over)
    {
        var plan = DragOutPlan.Make(Enumerable.Range(1, selected).Select(i => Plain(i)).ToList());
        Assert.Equal(Math.Min(selected, 200), plan.Files.Count);
        Assert.Equal(over, plan.OverFileLimit);
        Assert.Equal(over > 0, plan.Summary(plan.Files.Count, 0) != null);
    }

    [Fact]
    public void MixedSelectionWithMissingAndFailedExport()
    {
        var tracks = Enumerable.Range(1, 3).Select(i => Plain(i)).Append(Plain(4, missing: true))
            .Concat(Enumerable.Range(1, 22).Select(Cue)).ToList();
        var plan = DragOutPlan.Make(tracks);
        Assert.Equal(3, plan.Files.Count);
        Assert.Equal(20, plan.Cue.Count);
        // Один отрезок CUE не записался: уходит 3 + 19 = 22 из 26.
        Assert.Equal("Для переноса подготовлено 22 из 26: 2 сверх предела 20 треков CUE, 1 треков CUE не удалось записать, 1 файлов нет на диске",
            plan.Summary(22, 1));
        Assert.Equal(["1", "2", "3"], plan.Files.Select(t => t.Title)); // порядок выделения сохраняется
    }
}
