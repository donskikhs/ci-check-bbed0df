using Donskikh.Core.DJ;

namespace Donskikh.Core.Tests;

/// <summary>Память меряется у всего процесса, поэтому эти тесты идут одни: соседи выделяли свою и валили проверку.</summary>
[CollectionDefinition("memory", DisableParallelization = true)]
public sealed class MemoryCollection;

[Collection("memory")]
public sealed class TraktorMemoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-nml-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>Большая коллекция читается потоком: память под разбор не растёт с размером файла.</summary>
    [Fact]
    public void BigCollectionIsStreamed()
    {
        const int count = 150_000;
        var file = Path.Combine(_dir, "collection.nml");
        var pad = new string('x', 300);
        using (var w = new StreamWriter(file))
        {
            w.Write("<NML VERSION=\"20\"><COLLECTION>");
            for (var i = 0; i < count; i++) w.Write($"<ENTRY COMMENT=\"{pad}\"><LOCATION DIR=\"/:Music/:\" FILE=\"{i}.mp3\" VOLUME=\"C:\"></LOCATION><INFO RANKING=\"0\"></INFO></ENTRY>");
            w.Write($"</COLLECTION><PLAYLISTS><NODE TYPE=\"FOLDER\" NAME=\"$ROOT\"><SUBNODES COUNT=\"1\"><NODE TYPE=\"PLAYLIST\" NAME=\"Сет\"><PLAYLIST ENTRIES=\"1\" TYPE=\"LIST\" UUID=\"1\"><ENTRY><PRIMARYKEY TYPE=\"TRACK\" KEY=\"C:/:Music/:7.mp3\"></PRIMARYKEY></ENTRY></PLAYLIST></NODE></SUBNODES></NODE></PLAYLISTS></NML>");
        }
        Assert.True(new FileInfo(file).Length > 50_000_000);
        GC.Collect();
        var before = GC.GetTotalMemory(true);
        var library = TraktorLibrary.Read(file);
        Assert.Equal([@"C:\Music\7.mp3"], library.Playlists.Single().Files);
        Assert.Empty(library.Ratings);
        Assert.InRange(GC.GetTotalMemory(true) - before, long.MinValue, 10_000_000);
    }
}
