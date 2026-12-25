using Donskikh.Core.Database;
using Donskikh.Core.Library;
using static Donskikh.Core.Tests.TwoSpellingsTests;

namespace Donskikh.Core.Tests;

/// <summary>Тест, для которого на диске нужны «й» двух форм рядом: на APFS это один файл, на NTFS — два.</summary>
public sealed class TwoFormsOnDiskFactAttribute : FactAttribute
{
    public TwoFormsOnDiskFactAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Нужен диск, который различает формы Unicode (NTFS)"; }
}

/// <summary>Общие правила «точное имя важнее похожего» (W10 №8) — без диска и с двумя именами на настоящем NTFS.</summary>
public sealed class PathSpellingTests : IDisposable
{
    private static readonly string S = Path.DirectorySeparatorChar.ToString();
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-forms-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void ExcludedFolderDoesNotHideItsNeighbour()
    {
        string c = S + C("й"), d = S + D("й");
        var real = new ExcludedFolders([c], _ => true);
        Assert.True(real.Contains(c + S + "a.mp3"));
        Assert.False(real.Contains(d + S + "a.mp3"));
        Assert.True(new ExcludedFolders([c], _ => false).Contains(d + S + "a.mp3")); // записана прежней версией
    }

    [Fact]
    public void FileBelongsToTheFolderWithItsOwnSpelling()
    {
        string root = S + "m", c = root + S + C("й"), d = root + S + D("й");
        string? Owner(string path, params string[] folders) => FolderPath.Owner(folders, f => f, path);
        Assert.Equal(c, Owner(c + S + "a.mp3", root, d, c), StringComparer.Ordinal);
        Assert.Equal(d, Owner(d + S + "a.mp3", root, c, d), StringComparer.Ordinal);
        Assert.Equal(root, Owner(d + S + "a.mp3", root, c));
        Assert.Equal(c, Owner(d + S + "a.mp3", c), StringComparer.Ordinal);
        Assert.Null(Owner(root + S + C("й") + D("й") + S + "a.mp3", root + S + C("йй"), root + S + D("йй")));
    }

    [Fact]
    public void FolderShowsOnlyItsOwnFiles()
    {
        string c = S + C("й") + S + "a.mp3", d = S + D("й") + S + "b.mp3";
        Assert.Equal([c], FolderPath.Inside(S + C("й"), [c, d], p => p, formsDiffer: true));
        Assert.Equal([d], FolderPath.Inside(S + D("й"), [c, d], p => p, formsDiffer: true));
        Assert.Equal([d], FolderPath.Inside(S + C("й"), [d], p => p, formsDiffer: true)); // папка записана прежней версией
        Assert.Equal([c, d], FolderPath.Inside(S + C("й"), [c, d], p => p, formsDiffer: false));
    }

    [Fact]
    public void AmbiguousNameOnDiskIsNotChosen()
    {
        string c = S + C("йё"), d = S + D("йё");
        Assert.Equal(d, FolderPath.OnlySame([d, S + "x"], C("йё")), StringComparer.Ordinal);
        Assert.Null(FolderPath.OnlySame([c, d], C("й") + D("ё")));
    }

    [Fact]
    public void HiddenNameDoesNotHideItsNeighbour()
    {
        string c = C("/m/й.mp3"), d = D("/m/й.mp3");
        List<string> Hidden(string[] disk, string[] stored, bool own = false) => LibraryImporter.HiddenOnDisk(new HashSet<string> { c }, disk, stored, _ => own);
        Assert.Equal([c], Hidden([c, d], []));
        Assert.Equal([d], Hidden([d], []));          // тот же файл, записанный прежней версией
        Assert.Empty(Hidden([d], [], own: true));    // убранный существует отдельно
        Assert.Empty(Hidden([d], [d]));              // этот файл в медиатеке — его никто не убирал
    }

    // ── Настоящий диск с двумя именами ──

    private string Put(params string[] parts)
    {
        var path = Path.Combine([_dir, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.mp3"), path);
        return path;
    }

    [TwoFormsOnDiskFact]
    public void BothFoldersAndFilesAreImportedAndExcludedSeparately()
    {
        string c = Put("m", C("й"), "a.mp3"), d = Put("m", D("й"), "a.mp3"), fc = Put("m", C("ё.mp3")), fd = Put("m", D("ё.mp3"));
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        var importer = new LibraryImporter(db);
        Assert.Equal(4, importer.ImportFolder(Path.Combine(_dir, "m")).Added);
        Assert.Equal(1, repo.Exclude(Path.GetDirectoryName(c)!));
        repo.RemoveTracks([repo.TrackIdByPath(fc)!.Value]);
        importer.Scan();
        Assert.Equal(new[] { d, fd }.Order(StringComparer.Ordinal), repo.AllTracks().Where(t => !t.IsMissing).Select(t => t.FilePath).Order(StringComparer.Ordinal));
        Assert.Single(importer.ImportFiles([fc]));
        Assert.Empty(repo.HiddenPaths());
    }

    [TwoFormsOnDiskFact]
    public void ScanOfOneFolderDoesNotTouchTheOther()
    {
        string c = Put(C("й"), "a.mp3"), d = Put(D("й"), "b.mp3");
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        var importer = new LibraryImporter(db);
        importer.ImportFolder(Path.GetDirectoryName(c)!);
        importer.ImportFolder(Path.GetDirectoryName(d)!);
        importer.Scan([repo.Folders()[0].Id]);
        Assert.All(repo.AllTracks(), t => Assert.False(t.IsMissing));
        Assert.Equal(2, repo.AllTracks().Select(t => t.FolderId).Distinct().Count());
    }

    [TwoFormsOnDiskFact]
    public void BothCueImagesAreKept()
    {
        foreach (var name in new[] { C("й"), D("й") })
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tone.wav"), Path.Combine(_dir, name + ".wav"));
            File.WriteAllText(Path.Combine(_dir, name + ".cue"), $"FILE \"{name}.wav\" WAVE\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00\n");
        }
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        new LibraryImporter(db).ImportFolder(_dir);
        Assert.Equal(new[] { C("й.wav"), D("й.wav") }.Order(StringComparer.Ordinal),
            new LibraryRepository(db).AllTracks().Select(t => Path.GetFileName(t.MediaPath!)).Order(StringComparer.Ordinal));
    }
}
