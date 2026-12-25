using System.Text;
using Donskikh.Core.Database;
using Donskikh.Core.DJ;
using Donskikh.Core.Models;

namespace Donskikh.Core.Tests;

/// <summary>Аудит W10, №13: синхронизация и запись владельца — вместе или никак; пределы и отмена разбора.</summary>
public sealed class SyncAtomicTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-syncatomic-").FullName;
    private readonly LibraryDatabase _db;
    private readonly LibraryRepository _repo;
    private readonly List<string> _files = ["/m/a.mp3", "/m/b.mp3"];
    private readonly List<long> _ids;

    public SyncAtomicTests()
    {
        _db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        _repo = new LibraryRepository(_db);
        foreach (var f in _files) _repo.UpsertTrack(new Track { FilePath = f, Title = "t", Format = "MP3" });
        _ids = _files.Select(f => _repo.TrackIdByPath(f)!.Value).ToList();
    }

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_dir, true);
    }

    public static TheoryData<DJLibrarySync.Source> Sources => new(Enum.GetValues<DJLibrarySync.Source>());

    /// <summary>Всё, что может изменить синхронизация.</summary>
    private string State() => string.Join("\n", _repo.Playlists().Select(p => $"{p.Id}|{p.Name}|{p.ParentId}|{string.Join(",", _repo.PlaylistOwnTrackIds(p.Id))}"))
        + "\n" + string.Join(",", _repo.AllTracks().Select(t => t.Rating))
        + "\n" + string.Join("\n", Enum.GetValues<DJLibrarySync.Source>().Select(s => _repo.Setting(DJLibrarySync.OwnedKey(s)))) + "\n" + _repo.Setting(DJLibrarySync.RootsKey);

    private DJLibrarySync.Library Library(params string[] names) =>
        new(names.Select(n => new DJLibrarySync.SyncPlaylist(["Папка", n], _files)).ToList(), new Dictionary<string, int> { [_files[0]] = 5 }, 0);

    /// <summary>Сбой посреди работы: база отказывает в записи, которую делает именно этот шаг.</summary>
    private void Fail(string on) => _db.Execute($"CREATE TRIGGER fail BEFORE {on} BEGIN SELECT RAISE(ABORT, 'сбой'); END");
    private void Restore() => _db.Execute("DROP TRIGGER fail");

    private void ChangesNothing(Action act, string on)
    {
        var before = State();
        Fail(on);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(act);
        Restore();
        Assert.Equal(before, State());
    }

    private const string Settings = "INSERT ON settings WHEN NEW.key LIKE '%.owned'";

    [Theory, MemberData(nameof(Sources))]
    public void FailureAnywhereChangesNothing(DJLibrarySync.Source source)
    {
        // Зеркало 0.9–0.11 переименовывается той же транзакцией.
        var old = _repo.CreatePlaylist("Старое");
        _repo.SetSetting(DJLibrarySync.RootsKey, $"{{\"{source.Key()}\":{old}}}");
        void Sync(params string[] names) => DJLibrarySync.Synchronize(_repo, Library(names), source);
        string[] steps = [Settings, "UPDATE OF rating ON tracks", "INSERT ON playlists WHEN NEW.name = 'Два'", "INSERT ON playlist_tracks WHEN NEW.position = 1"];
        foreach (var step in steps) ChangesNothing(() => Sync("Один", "Два"), step);

        Sync("Один", "Два");
        Assert.Equal([5, 0], _repo.AllTracks().OrderBy(t => t.Id).Select(t => t.Rating));
        Assert.Equal(1, _repo.Playlists().Count(p => p.Name == source.RootName())); // после сбоев — один набор
        Assert.Equal(4 + 1, _repo.Playlists().Count);
        Assert.Equal(_ids, _repo.PlaylistOwnTrackIds(_repo.Playlists().Single(p => p.Name == "Два").Id));

        // Повтор, «Убрать» и «Убрать раздел» — тоже целиком.
        foreach (var step in steps[..1].Append("DELETE ON playlist_tracks")) ChangesNothing(() => Sync("Один", "Новый"), step);
        var stale = DJLibrarySync.Synchronize(_repo, Library("Один"), source).Stale.Select(s => s.Key).ToList();
        ChangesNothing(() => DJLibrarySync.RemoveStale(_repo, source, stale), Settings);
        ChangesNothing(() => DJLibrarySync.RemoveSection(_repo, source), Settings);
        ChangesNothing(() => DJLibrarySync.RemoveSection(_repo, source), "DELETE ON playlists WHEN OLD.name = 'Папка'");
        Assert.Equal(1, DJLibrarySync.RemoveStale(_repo, source, stale));
        Assert.Null(DJLibrarySync.RemoveSection(_repo, source));
        Assert.Equal([$"{source.RootName()} (прежняя синхронизация)"], _repo.Playlists().Select(p => p.Name));
    }

    [Fact]
    public void CancelledSyncChangesNothing()
    {
        var before = State();
        using var cts = new CancellationTokenSource();
        // Отмена приходит посреди применения: второй плейлист спрашивает имя — к этому времени первый уже записан.
        var library = Library("Один") with { Playlists = [new(["Один"], _files), new(new CancelOnRead(cts), _files), new(["Три"], _files)] };
        Assert.Throws<OperationCanceledException>(() => DJLibrarySync.Synchronize(_repo, library, DJLibrarySync.Source.Traktor, cts.Token));
        Assert.Equal(before, State());
        Assert.Throws<OperationCanceledException>(() => DJLibrarySync.Synchronize(_repo, Library("Один"), DJLibrarySync.Source.Traktor, cts.Token));
        _repo.SetSetting("после", "1"); // соединение свободно: транзакция не осталась открытой
    }

    private sealed class CancelOnRead(CancellationTokenSource cts) : IReadOnlyList<string>
    {
        private int _reads;
        public string this[int index] { get { if (++_reads == 2) cts.Cancel(); return "Два"; } }
        public int Count => 1;
        public IEnumerator<string> GetEnumerator() { yield return "Два"; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Пока идёт запись, выход из программы её видит и ждёт.</summary>
    [Fact]
    public void ApplyingIsCriticalWork()
    {
        IReadOnlyList<string> during = [];
        var library = Library("Один") with { Playlists = [new SpyPath(() => during = CriticalWork.Names).Playlist] };
        DJLibrarySync.Synchronize(_repo, library, DJLibrarySync.Source.ITunes);
        Assert.Contains("синхронизация itunes", during);
    }

    private sealed class SpyPath(Action read) : IReadOnlyList<string>
    {
        public DJLibrarySync.SyncPlaylist Playlist => new(this, []);
        public string this[int index] { get { read(); return "Один"; } }
        public int Count => 1;
        public IEnumerator<string> GetEnumerator() { yield return "Один"; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Сбой вложенного шага, который перехватили, отменяет только этот шаг.</summary>
    [Fact]
    public void CaughtInnerFailureUndoesOnlyThatStep()
    {
        var list = _repo.CreatePlaylist("Сет");
        _repo.Atomically(() =>
        {
            _repo.AppendToPlaylist(list, [_ids[0]]);
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => _repo.ReplacePlaylistEntries(list, [_ids[1], 999_999])); // такого трека нет
            _repo.AppendToPlaylist(list, [_ids[1]]);
            return 0;
        });
        Assert.Equal(_ids, _repo.PlaylistOwnTrackIds(list));
    }

    // ── Пределы и отмена разбора ─────────────────────────────────────────────

    private static MemoryStream Nml(string nodes) => new(Encoding.UTF8.GetBytes($"<NML><COLLECTION/><PLAYLISTS><NODE TYPE=\"FOLDER\" NAME=\"$ROOT\">{nodes}</NODE></PLAYLISTS></NML>"));
    private static string Nested(string open, string close, int depth) => string.Concat(Enumerable.Repeat(open, depth)) + string.Concat(Enumerable.Repeat(close, depth));

    private static void AssertTooBig(Action read)
    {
        var ex = Assert.Throws<DJLibrarySync.SyncException>(read);
        Assert.Contains("слишком много записей", ex.Message);
        Assert.True(ex.Damaged); // выбор файла не забывается
    }

    [Fact]
    public void TraktorLimits()
    {
        var folder = "<NODE TYPE=\"FOLDER\" NAME=\"f\">";
        AssertTooBig(() => TraktorLibrary.Parse(Nml(Nested(folder, "</NODE>", 100_000))));
        Assert.Empty(TraktorLibrary.Parse(Nml(Nested(folder, "</NODE>", 100))).Playlists);
        var list = "<NODE TYPE=\"PLAYLIST\" NAME=\"a\"><PLAYLIST><ENTRY><PRIMARYKEY KEY=\"C:/:a.mp3\"/></ENTRY><ENTRY><PRIMARYKEY KEY=\"C:/:a.mp3\"/></ENTRY></PLAYLIST></NODE>";
        AssertTooBig(() => TraktorLibrary.Parse(Nml(list + list), new XmlLimits(Playlists: 2)));
        AssertTooBig(() => TraktorLibrary.Parse(Nml(list), new XmlLimits(Entries: 1)));
        AssertTooBig(() => TraktorLibrary.Parse(Nml(list), new XmlLimits(Elements: 5)));
        var files = TraktorLibrary.Parse(Nml(list + list)).Playlists.SelectMany(p => p.Files).ToList();
        Assert.All(files, f => Assert.Same(files[0], f)); // повтор трека не занимает память ещё раз
    }

    /// <summary>Очень глубокая вложенность роняла процесс переполнением стека: у этих программ разбор рекурсивный.</summary>
    [Fact]
    public void DeepDocumentsAreRefused()
    {
        AssertTooBig(() => DJLibrarySync.Rekordbox("<DJ_PLAYLISTS><PLAYLISTS>" + Nested("<NODE Type=\"0\" Name=\"f\">", "</NODE>", 100_000) + "</PLAYLISTS></DJ_PLAYLISTS>"));
        AssertTooBig(() => DJLibrarySync.ITunesXml("<plist>" + Nested("<dict><key>a</key>", "</dict>", 100_000) + "</plist>"));
        var lists = Directory.CreateDirectory(Path.Combine(_dir, "VirtualDJ", "MyLists")).FullName;
        File.WriteAllText(Path.Combine(lists, "Глубокий.vdjfolder"), Nested("<a>", "</a>", 100_000));
        File.WriteAllText(Path.Combine(lists, "Обычный.vdjfolder"), "<VirtualFolder><song path=\"/a.mp3\"/></VirtualFolder>");
        var library = DJLibrarySync.VirtualDJ(Path.Combine(_dir, "VirtualDJ"));
        Assert.Equal(["Обычный"], library.Playlists.Select(p => p.Path.Single())); // один плохой список не мешает остальным
        Assert.True(library.IsIncomplete);
    }

    /// <summary>DOCTYPE, с которым iTunes пишет файл, чтению не мешает.</summary>
    [Fact]
    public void ITunesDoctypeIsIgnored() => Assert.Empty(DJLibrarySync.ITunesXml("""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple Computer//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0"><dict><key>Tracks</key><dict/><key>Playlists</key><array/></dict></plist>
        """).Playlists);

    [Fact]
    public void ReadingIsCancelled()
    {
        var cancelled = new CancellationToken(true);
        var many = string.Concat(Enumerable.Repeat("<NODE/>", 5000));
        Assert.Throws<OperationCanceledException>(() => TraktorLibrary.Parse(Nml(many), cancelled));
        Assert.Throws<OperationCanceledException>(() => DJLibrarySync.Rekordbox($"<DJ_PLAYLISTS>{many}</DJ_PLAYLISTS>", cancelled));
        Assert.Throws<OperationCanceledException>(() => DJLibrarySync.ITunesXml($"<plist>{many}</plist>", cancelled));
        var serato = Directory.CreateDirectory(Path.Combine(_dir, "_Serato_", "Subcrates")).FullName;
        File.WriteAllBytes(Path.Combine(serato, "a.crate"), []);
        Assert.Throws<OperationCanceledException>(() => DJLibrarySync.Serato(Path.Combine(_dir, "_Serato_"), cancelled));
        var lists = Directory.CreateDirectory(Path.Combine(_dir, "VirtualDJ", "MyLists")).FullName;
        File.WriteAllText(Path.Combine(lists, "a.vdjfolder"), "<VirtualFolder/>");
        Assert.Throws<OperationCanceledException>(() => DJLibrarySync.VirtualDJ(Path.Combine(_dir, "VirtualDJ"), cancelled));
    }
}
