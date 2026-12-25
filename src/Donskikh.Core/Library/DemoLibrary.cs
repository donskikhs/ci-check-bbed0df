using Donskikh.Core.Database;
using Donskikh.Core.Models;

namespace Donskikh.Core.Library;

/// <summary>
/// Демо-медиатека для проверки скорости на 25 000+ треков (как тест с 20 000 треков на Mac):
/// записи без настоящих файлов в папке, которой нет на диске (проверка папок их не трогает —
/// папка «недоступна»). Повторяемо: одинаковое число даёт одинаковые данные.
/// </summary>
public static class DemoLibrary
{
    private static readonly string[] Artists =
        ["Винтаж", "Моя Мишель", "Artik & Asti", "Zivert", "Dua Lipa", "Calvin Harris", "Мот", "Ёлка", "Bakermat", "Fisher",
         "Purple Disco Machine", "Монеточка", "Michael Calfan", "Tiësto", "Мумий Тролль", "HammAli & Navai"];
    private static readonly string[] Words =
        ["Зима", "Сердце", "Night", "Love", "Дорога", "Summer", "Огни", "Dance", "Город", "Fire", "Небо", "Groove", "Музыка", "Time"];
    private static readonly string[] Genres = ["House", "Pop", "Deep House", "Techno", "Поп", "Dance", "Nu Disco", "Hip-Hop"];
    private static readonly string[] Keys = ["8A", "9A", "10B", "5A", "12B", "1A", "4B", "7A", "11A", "3B"];
    private static readonly string[] Formats = ["MP3", "FLAC", "AAC", "WAV", "AIFF", "ALAC"];

    public static string Root => OperatingSystem.IsWindows() ? @"Z:\DONSKIKH-Demo" : "/DONSKIKH-Demo";

    public static void Fill(LibraryRepository repo, int count)
    {
        var rnd = new Random(85);
        var folderId = repo.AddFolder(Root);
        var now = LibraryRepository.Now();
        using var tx = repo.BeginTransaction();
        string lastArtist = "", lastTitle = "";
        double lastDuration = 0;
        for (var i = 0; i < count; i++)
        {
            var artist = Artists[rnd.Next(Artists.Length)];
            var title = $"{Words[rnd.Next(Words.Length)]} {Words[rnd.Next(Words.Length)]} {i % 97}";
            var duration = 150 + rnd.Next(300) + rnd.NextDouble();
            // Каждый 50-й трек — копия предыдущего в другом формате (для раздела «Дубликаты»).
            if (i % 50 == 1) { artist = lastArtist; title = lastTitle; duration = lastDuration + 0.5; }
            (lastArtist, lastTitle, lastDuration) = (artist, title, duration);
            var format = Formats[rnd.Next(Formats.Length)];
            var sub = $"Сет {i % 40 + 1}{Path.DirectorySeparatorChar}{Genres[i % Genres.Length]}";
            var key = rnd.Next(5) == 0 ? null : Keys[rnd.Next(Keys.Length)];
            repo.UpsertTrack(new Track
            {
                FilePath = Path.Combine(Root, sub, $"{artist} - {title} ({i}).{format.ToLowerInvariant()}"),
                FolderId = folderId,
                Title = title,
                Artist = artist,
                Album = $"Альбом {i % 300}",
                Genre = Genres[rnd.Next(Genres.Length)],
                Year = 1995 + rnd.Next(31),
                Duration = duration,
                Bitrate = format == "MP3" ? 320_000 : 1_411_000,
                SampleRate = 44_100,
                Channels = 2,
                Format = format,
                FileSize = 4_000_000 + rnd.Next(40_000_000),
                Bpm = rnd.Next(4) == 0 ? null : 90 + rnd.Next(60),
                MusicalKey = key,
                CamelotKey = key,
                DateAdded = now - i * 60,
                FileModified = now - i * 60,
                Comment = rnd.Next(10) == 0 ? "демо" : null,
            }, tx);
        }
        tx.Commit();
    }
}
