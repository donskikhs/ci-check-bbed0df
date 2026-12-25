using Donskikh.Core.Database;
using Donskikh.Core.Library;
using Donskikh.Core.Tags;

namespace Donskikh.Core.Tests;

/// <summary>Сохранность медиатеки — исправления Mac 1.1.8–1.1.9 (аудит 1.1.7), перенесённые в Windows.</summary>
public sealed class LibraryProtectionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-prot-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var d in Directory.EnumerateDirectories(_dir, "*", SearchOption.AllDirectories))
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(d, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.Delete(_dir, true);
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public void TagEditKeepsAnalysis()
    {
        // Mac 1.1.8 (аудит № 7): своя запись в файл не стирает анализ и рассчитанную громкость.
        var music = Directory.CreateDirectory(Path.Combine(_dir, "music")).FullName;
        File.Copy(Fixture("tone.mp3"), Path.Combine(music, "a.mp3"));
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        new LibraryImporter(db).ImportFolder(music);
        var track = repo.AllTracks().Single();
        repo.SaveAnalysis(track.Id, new AnalysisValues(124, "Am", 0.1, 0, 1, -12, 0.9, 124));
        repo.SetCalculatedReplayGain(track.Id, -3, 0.9, null, null, null);
        Thread.Sleep(1100); // время изменения файла — другая секунда
        var edit = new TagEdit();
        edit.Values[TagField.Genre] = "House";
        var result = TagEditing.Apply(repo, [repo.AllTracks().Single()], edit);
        Assert.Equal(1, result.WrittenToFiles);
        var after = repo.AllTracks().Single();
        Assert.Equal("House", after.Genre);
        Assert.True(after.IsAnalyzed);
        Assert.Equal(-3, after.RgCalcTrackGain);
        // Повторная проверка папки тоже не считает файл изменённым.
        new LibraryImporter(db).Scan();
        Assert.True(repo.AllTracks().Single().IsAnalyzed);
    }

    [Fact]
    public void CueTracksStillPlayAfterFolderMove()
    {
        // Mac 1.1.8 (аудит № 6): после переноса папки у треков CUE менялся только путь записи.
        var music = Directory.CreateDirectory(Path.Combine(_dir, "music")).FullName;
        var album = Directory.CreateDirectory(Path.Combine(music, "Альбом")).FullName;
        File.Copy(Fixture("tone.wav"), Path.Combine(album, "image.wav"));
        File.WriteAllText(Path.Combine(album, "image.cue"), """
            PERFORMER "Кино"
            TITLE "Альбом"
            FILE "image.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Первый"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Второй"
                INDEX 01 00:00:30
            """);
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        new LibraryImporter(db).ImportFolder(music);
        var before = repo.AllTracks().Where(t => t.IsCueTrack).ToList();
        Assert.Equal(2, before.Count);
        repo.SetRating([before[0].Id], 5);

        Directory.Move(album, Path.Combine(music, "Альбом (2024)"));
        var summary = new LibraryImporter(db).Scan();
        var after = repo.AllTracks().Where(t => t.IsCueTrack).ToList();
        Assert.Equal(2, summary.Moved);
        Assert.Equal(before.Select(t => t.Id).Order(), after.Select(t => t.Id).Order()); // те же записи
        Assert.All(after, t => Assert.True(File.Exists(t.AudioPath), t.AudioPath));
        Assert.All(after, t => Assert.Contains("Альбом (2024)", t.CuePath));
        Assert.Equal(5, after.Single(t => t.Id == before[0].Id).Rating);
        Assert.DoesNotContain(after, t => t.IsMissing);
    }

    [Fact]
    public void UnreadableFolderDoesNotMarkTracksMissing()
    {
        if (OperatingSystem.IsWindows()) return; // права папки здесь задаются средствами Unix
        // Mac 1.1.8 (аудит № 9): обход папки без доступа — пустой список, все треки «пропадали».
        var music = Directory.CreateDirectory(Path.Combine(_dir, "music")).FullName;
        File.Copy(Fixture("tone.mp3"), Path.Combine(music, "a.mp3"));
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var repo = new LibraryRepository(db);
        new LibraryImporter(db).ImportFolder(music);
        File.SetUnixFileMode(music, UnixFileMode.None);
        var summary = new LibraryImporter(db).Scan();
        File.SetUnixFileMode(music, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Equal(1, summary.UnavailableFolders);
        Assert.False(repo.AllTracks().Single().IsMissing);
    }

    [Fact]
    public void WeeklyAutoBackupAndDeletingABackup()
    {
        var libraryPath = Path.Combine(_dir, "library.sqlite");
        string first;
        using (var db = new LibraryDatabase(libraryPath))
        {
            var week = TimeSpan.FromDays(7);
            var t0 = new DateTime(2026, 12, 1, 10, 0, 0);
            first = LibraryBackup.CreateAutoIfDue(db, t0, week)!;
            Assert.NotNull(first);
            Assert.Null(LibraryBackup.CreateAutoIfDue(db, t0.AddDays(3), week)); // раз в неделю, а не в сутки
            Assert.NotNull(LibraryBackup.CreateAutoIfDue(db, t0.AddDays(7), week));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        // Копию, из которой запланировано восстановление, удалить нельзя.
        LibraryBackup.ScheduleRestore(libraryPath, first);
        Assert.Throws<LibraryBackup.BackupException>(() => LibraryBackup.Delete(libraryPath, first));
        LibraryBackup.CancelRestore(libraryPath);
        LibraryBackup.Delete(libraryPath, first);
        Assert.False(File.Exists(first));
        Assert.Single(LibraryBackup.List(LibraryBackup.DirectoryFor(libraryPath)));
        // Чужой файл (не из папки копий) — не удаляется.
        var outside = Path.Combine(_dir, "library-20261201-100000-auto.sqlite");
        File.WriteAllText(outside, "x");
        Assert.Throws<LibraryBackup.BackupException>(() => LibraryBackup.Delete(libraryPath, outside));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void BackupsRotateAndRestoreOnNextStart()
    {
        var music = Directory.CreateDirectory(Path.Combine(_dir, "music")).FullName;
        File.Copy(Fixture("tone.mp3"), Path.Combine(music, "a.mp3"));
        File.Copy(Fixture("tone.flac"), Path.Combine(music, "b.flac"));
        var libraryPath = Path.Combine(_dir, "library.sqlite");
        string backup;
        using (var db = new LibraryDatabase(libraryPath))
        {
            var repo = new LibraryRepository(db);
            new LibraryImporter(db).ImportFolder(music);
            repo.SetRating([repo.AllTracks()[0].Id], 4);
            // Автокопия — раз в сутки.
            var t0 = new DateTime(2026, 11, 26, 10, 0, 0);
            Assert.NotNull(LibraryBackup.CreateAutoIfDue(db, t0));
            Assert.Null(LibraryBackup.CreateAutoIfDue(db, t0.AddHours(5)));
            Assert.NotNull(LibraryBackup.CreateAutoIfDue(db, t0.AddHours(24)));
            for (var i = 2; i < 9; i++) LibraryBackup.CreateAutoIfDue(db, t0.AddDays(i));
            Assert.Equal(LibraryBackup.AutoKept, LibraryBackup.List(LibraryBackup.DirectoryFor(libraryPath)).Count(b => b.Kind == LibraryBackup.AutoKind));
            // Две защитные копии в одну секунду — обе (вторая с номером), не отказ.
            backup = LibraryBackup.Create(db, LibraryBackup.ProtectiveKind, t0);
            var second = LibraryBackup.Create(db, LibraryBackup.ProtectiveKind, t0);
            Assert.NotEqual(backup, second);
            repo.RemoveTracks(repo.AllTracks().Select(t => t.Id).ToList());
            Assert.Empty(repo.AllTracks());
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        LibraryBackup.ScheduleRestore(libraryPath, backup);
        Assert.Equal(backup, LibraryBackup.ApplyPendingRestore(libraryPath));
        Assert.False(LibraryBackup.HasPendingRestore(libraryPath));
        using (var db = new LibraryDatabase(libraryPath))
        {
            var tracks = new LibraryRepository(db).AllTracks();
            Assert.Equal(2, tracks.Count);
            Assert.Contains(tracks, t => t.Rating == 4);
        }
        // Перед восстановлением сделана копия текущего (пустого) состояния.
        Assert.Contains(LibraryBackup.List(LibraryBackup.DirectoryFor(libraryPath)), b => b.Kind == LibraryBackup.RestoreKind);
    }

    [Fact]
    public void BrokenBackupIsRefused()
    {
        var bad = Path.Combine(_dir, "library-20261126-100000-manual.sqlite");
        File.WriteAllText(bad, "это не база");
        Assert.Throws<LibraryBackup.BackupException>(() => LibraryBackup.ScheduleRestore(Path.Combine(_dir, "library.sqlite"), bad));
        Assert.False(LibraryBackup.HasPendingRestore(Path.Combine(_dir, "library.sqlite")));
    }

    // ── Mac 1.1.15: повреждённая медиатека и место на диске ────────────────────

    private string NewLibrary(string music, out long tracks)
    {
        var path = Path.Combine(_dir, "library.sqlite");
        using (var db = new LibraryDatabase(path))
        {
            new LibraryImporter(db).ImportFolder(music);
            tracks = new LibraryRepository(db).AllTracks().Count;
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        return path;
    }

    private static void Garble(string path, long from, int count)
    {
        using var f = File.OpenWrite(path);
        f.Position = from;
        var junk = new byte[count];
        new Random(7).NextBytes(junk);
        f.Write(junk);
    }

    private static Exception? OpenError(string path)
    {
        try
        {
            using var db = new LibraryDatabase(path);
            new LibraryRepository(db).CheckReadable();
            return null;
        }
        catch (Exception ex) { return ex; }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); }
    }

    [Fact]
    public void DamagedLibraryIsRestoredFromBackupOrStartedFresh()
    {
        var music = Directory.CreateDirectory(Path.Combine(_dir, "music")).FullName;
        File.Copy(Fixture("tone.mp3"), Path.Combine(music, "a.mp3"));
        var path = NewLibrary(music, out var count);
        using (var db = new LibraryDatabase(path)) LibraryBackup.Create(db, LibraryBackup.AutoKind);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        Garble(path, 0, 100); // заголовок — «это не база»
        var error = OpenError(path);
        Assert.NotNull(error);
        Assert.True(LibraryRecovery.IsCorruption(error!), error!.Message);
        var (outcome, source) = LibraryRecovery.Recover(path);
        Assert.Equal(LibraryRecovery.Outcome.FromBackup, outcome);
        Assert.NotNull(source);
        Assert.Null(OpenError(path));
        using (var db = new LibraryDatabase(path)) Assert.Equal(count, new LibraryRepository(db).AllTracks().Count);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var dir = LibraryBackup.DirectoryFor(path);
        Assert.Contains(LibraryBackup.List(dir), b => b.Kind == LibraryRecovery.DamagedKind); // повреждённый не выброшен

        // Копий нет вовсе — новая пустая медиатека, а не вечная ошибка при каждом запуске.
        foreach (var b in LibraryBackup.List(dir).Where(b => b.Kind != LibraryRecovery.DamagedKind)) File.Delete(b.Path);
        Garble(path, 0, 100);
        Assert.Equal(LibraryRecovery.Outcome.Fresh, LibraryRecovery.Recover(path).Outcome);
        Assert.Null(OpenError(path));
        Assert.Equal(2, LibraryBackup.List(dir).Count(b => b.Kind == LibraryRecovery.DamagedKind));
        Garble(path, 0, 100);
        LibraryRecovery.Recover(path);
        Assert.Equal(2, LibraryBackup.List(dir).Count(b => b.Kind == LibraryRecovery.DamagedKind)); // держатся 2 последних
    }

    /// <summary>Номер корневой страницы объекта схемы и размер страницы (база без -wal).</summary>
    private static (long Page, int Size) RootPage(string path, string name)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "PRAGMA page_size";
        var size = Convert.ToInt32(cmd.ExecuteScalar());
        cmd.CommandText = "SELECT rootpage FROM sqlite_master WHERE name = $n";
        cmd.Parameters.AddWithValue("$n", name);
        return (Convert.ToInt64(cmd.ExecuteScalar()), size);
    }

    /// <summary>
    /// Аудит 08.12: испорченная страница индекса — данные спасаются целиком (VACUUM INTO, раньше этот путь тестами не
    /// проходился); повреждённые строки треков замечаются при открытии (раньше COUNT(*) шёл по индексу и их не видел).
    /// </summary>
    [Fact]
    public void DamagedIndexIsSalvagedAndDamagedRowsAreNoticed()
    {
        var music = Directory.CreateDirectory(Path.Combine(_dir, "music")).FullName;
        File.Copy(Fixture("tone.mp3"), Path.Combine(music, "a.mp3"));
        var path = NewLibrary(music, out var count);
        using (var db = new LibraryDatabase(path))
        {
            var repo = new LibraryRepository(db);
            for (var i = 0; i < 400; i++) repo.SetSetting($"key.{i:D4}", new string('x', 40));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var (index, size) = RootPage(path, "sqlite_autoindex_settings_1");
        Garble(path, (index - 1) * size + 8, size - 8);
        var damaged = OpenError(path);
        Assert.NotNull(damaged);
        Assert.True(LibraryRecovery.IsCorruption(damaged!), damaged!.Message);
        Assert.Equal(LibraryRecovery.Outcome.Salvaged, LibraryRecovery.Recover(path).Outcome);
        Assert.Null(OpenError(path));
        using (var db = new LibraryDatabase(path))
        {
            var repo = new LibraryRepository(db);
            Assert.Equal(new string('x', 40), repo.Setting("key.0399"));
            Assert.Equal(count, repo.AllTracks().Count);
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Assert.Contains(LibraryBackup.List(LibraryBackup.DirectoryFor(path)), b => b.Kind == LibraryRecovery.DamagedKind);

        var (tracks, _) = RootPage(path, "tracks");
        Garble(path, (tracks - 1) * size + 8, size - 8);
        var error = OpenError(path);
        Assert.NotNull(error);
        Assert.True(LibraryRecovery.IsCorruption(error!), error!.Message);
    }

    [Fact]
    public void BusyDatabaseIsNotCorruption()
    {
        Assert.False(LibraryRecovery.IsCorruption(new Microsoft.Data.Sqlite.SqliteException("database is locked", 5)));
        Assert.False(LibraryRecovery.IsCorruption(new IOException("нет доступа")));
        Assert.True(LibraryRecovery.IsCorruption(new InvalidOperationException("x", new Microsoft.Data.Sqlite.SqliteException("malformed", 11))));
    }

    [Fact]
    public void ProtectiveCopiesKeepFiveManualAreNeverPruned()
    {
        using var db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        var t0 = new DateTime(2026, 12, 1, 10, 0, 0);
        for (var i = 0; i < 8; i++) LibraryBackup.Create(db, LibraryBackup.ProtectiveKind, t0.AddMinutes(i));
        for (var i = 0; i < 7; i++) LibraryBackup.Create(db, LibraryBackup.ManualKind, t0.AddMinutes(i));
        var list = LibraryBackup.List(LibraryBackup.DirectoryFor(db.Path));
        Assert.Equal(5, list.Count(b => b.Kind == LibraryBackup.ProtectiveKind));
        Assert.Equal(7, list.Count(b => b.Kind == LibraryBackup.ManualKind));
    }
}
