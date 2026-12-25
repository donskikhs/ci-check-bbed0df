using Donskikh.Core;
using Donskikh.Core.DJ;
using Donskikh.Core.Models;
using Donskikh.Core.Tags;

namespace Donskikh.App;

/// <summary>
/// Метки между медиатекой и тегами Serato файла — одно место для панели меток, «Расставить hot cue», экспорта и дозаписи после
/// запуска (как <c>CueTagSync</c> на Mac). Каждая кнопка сверяется трижды: в файле при прошлой сверке, в файле сейчас и в плеере
/// (<see cref="Core.Database.LibraryRepository.MergeFileCues"/>). Изменённое в Serato приходит в плеер, изменённое в плеере — в файл;
/// изменилось и там, и там — спор: файл не пишется, решает человек (<see cref="ResolveAsync"/>).
/// </summary>
internal static class SeratoCueSync
{
    private const int Attempts = 4;

    /// <summary>
    /// Чтение и запись одного файла — по очереди: запись панели и «Расставить hot cue» не обгоняют друг друга, а чтение,
    /// начатое до записи, не применяется после неё. По треку, чтобы долгая запись одного не держала метки другого; у каждой
    /// медиатеки свои — работа, застрявшая на закрытой медиатеке, не держит новую.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LibraryService, SemaphoreSlim[]> Gates = [];

    /// <summary>Для проверок: файл открылся, метки ещё не прочитаны; файл прочитан, с медиатекой ещё не слит. Видны только в своём потоке вызовов.</summary>
    internal static readonly AsyncLocal<Action<string>?> BeforeRead = new(), AfterRead = new();

    private static SemaphoreSlim GateOf(LibraryService library, long trackId) =>
        Gates.GetValue(library, _ => [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))])[(int)(trackId & 63)];

    /// <summary>
    /// Сверить метки медиатеки с файлом; сам файл не меняется. Файла нет или он занят — исключение: считать такой файл прочитанным
    /// нельзя, метки Serato потерялись бы. <c>null</c> — читать нечего.
    /// </summary>
    /// <param name="required">Читать, даже если дата файла прежняя (её умеют сохранять): дальше кнопки будут занимать.</param>
    public static async Task<CueMerge?> ImportAsync(LibraryService library, Track track, bool required = false)
    {
        if (track.IsCueTrack || (!required && !File.Exists(track.FilePath))) return null;
        var gate = GateOf(library, track.Id);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var version = await Task.Run(() =>
            {
                using var _ = new FileStream(track.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return FileStamp.Read(track.FilePath);
            }).ConfigureAwait(false);
            if (!required && !await library.Run(r => r.NeedsSeratoImport(track.Id, version) || !r.HasFileRow(track.Id) || !r.HasCueSnapshot(track.Id)).ConfigureAwait(false)) return null;
            BeforeRead.Value?.Invoke(track.FilePath);
            return await MergeAsync(library, track, null).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private static async Task<CueMerge?> MergeAsync(LibraryService library, Track track, CueAnswer? answer)
    {
        var (markup, read) = await ReadAsync(track).ConfigureAwait(false);
        var merge = await library.Run(r => r.TrackById(track.Id) == null ? null : r.MergeFileCues(track.Id, markup, read, track.Duration, answer)).ConfigureAwait(false);
        if (merge?.Changed > 0) AppLog.Info($"Метки трека #{track.Id} обновлены из файла: {merge.Changed}");
        return merge;
    }

    /// <summary>Разметка и версия файла, из которой она прочитана: файл, изменённый посреди чтения, читается заново.</summary>
    private static async Task<(SeratoMarkup Markup, FileStamp Version)> ReadAsync(Track track)
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            var read = await Task.Run<(SeratoMarkup, FileStamp)?>(() =>
            {
                var version = FileStamp.Read(track.FilePath);
                try
                {
                    var markup = SeratoMarkup.Load(track.FilePath, track.Id);
                    return FileStamp.Read(track.FilePath) == version ? (markup, version) : null;
                }
                // Прочитано посреди чужой записи — не повреждение, а повод повторить.
                catch (SeratoMarkupException) when (FileStamp.Read(track.FilePath) != version) { return null; }
            }).ConfigureAwait(false);
            if (read is { } done) { AfterRead.Value?.Invoke(track.FilePath); return done; }
            await Task.Delay(50 * attempt).ConfigureAwait(false);
        }
        throw new FileChangedException();
    }

    /// <summary>
    /// Все метки трека из медиатеки — в теги файла: прочитать файл, сверить, записать — и прочитать обратно. Файл изменился между
    /// чтением и записью — всё заново, несколько раз не вышло — исключение, файл не тронут. Не вышло — исключение.
    /// </summary>
    /// <param name="onlyIfBehind">Писать, только если отметка «теги отстают» ещё стоит (запись могла закончиться раньше).</param>
    /// <returns>Сверка; в ней <see cref="CueMerge.Dispute"/> — файл не тронут, надо спросить. <c>null</c> — писать нечего.</returns>
    public static async Task<CueMerge?> WriteAsync(LibraryService library, Track track, bool onlyIfBehind = false, CueAnswer? answer = null)
    {
        // Выход ждёт и очередь к файлу: отметка «отстаёт» переживёт выход, но лучше записать сразу.
        using var critical = CriticalWork.Begin($"метки в файл трека #{track.Id}");
        var gate = GateOf(library, track.Id);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var changed = 0;
            for (var attempt = 1; ; attempt++)
            {
                // Трек — из медиатеки: файл могли перенести, а без трека (убран из медиатеки) пустой список стёр бы метки файла.
                var id = track.Id;
                var fresh = await library.Run(r => onlyIfBehind && !r.AreTagsBehind(id) ? null : r.TrackById(id)).ConfigureAwait(false);
                if (fresh == null || fresh.IsCueTrack) return null;
                track = fresh;
                try
                {
                    var merge = await WriteOnceAsync(library, track, answer, n => changed += n).ConfigureAwait(false);
                    if (merge != null) merge.Changed = changed;
                    if (merge?.Dispute is { } d) AppLog.Info($"Метки трека #{id} не записаны: {d.Cells.Count} изменены и в файле, и в плеере");
                    return merge;
                }
                catch (FileChangedException) when (attempt < Attempts)
                {
                    AppLog.Info($"Файл трека #{track.Id} изменился между чтением и записью меток — ещё раз");
                    await Task.Delay(50 * attempt).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) when (answer is { KeepPlayer: true })
        {
            await library.Run(r => r.ReopenDispute(track.Id, answer.Dispute)).ConfigureAwait(false);
            throw;
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Ответ на спор: метки плеера заменяют изменённые в файле или наоборот. Пока человек думал, спорная кнопка изменилась — ответ на
    /// неё не действует, вернётся новый спор. <paramref name="write"/> — писать и файл; иначе выбор запоминается в медиатеке.
    /// </summary>
    public static async Task<CueMerge?> ResolveAsync(LibraryService library, Track track, CueAnswer answer, bool write)
    {
        if (track.IsCueTrack) return null;
        if (SeratoTags.CanWrite(track.FilePath) && (write || await library.Run(r => r.AreTagsBehind(track.Id)).ConfigureAwait(false)))
            return await WriteAsync(library, track, answer: answer).ConfigureAwait(false);
        var gate = GateOf(library, track.Id);
        await gate.WaitAsync().ConfigureAwait(false);
        try { return await MergeAsync(library, track, answer).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private static async Task<CueMerge?> WriteOnceAsync(LibraryService library, Track track, CueAnswer? answer, Action<int> changed)
    {
        var (markup, source) = await ReadAsync(track).ConfigureAwait(false);
        if (!SeratoTags.CanWrite(track.FilePath)) throw new NotSupportedException($"Метки Serato в «{Path.GetExtension(track.FilePath)}» не записываются");
        var merge = await library.Run(r => r.TrackById(track.Id) == null ? null : r.MergeFileCues(track.Id, markup, source, track.Duration, answer)).ConfigureAwait(false);
        if (merge == null) return null;
        changed(merge.Changed);
        if (merge.Dispute != null) return merge;
        if (markup.Differs(merge.Target, merge.Kept))
        {
            var written = markup.With(merge.Target, merge.Kept, track.Id);
            var ours = await Task.Run(() => markup.Replace(track.FilePath, written)).ConfigureAwait(false);
            await library.Run(r =>
            {
                if (r.TrackById(track.Id) is not { } row) return;
                r.FileCuesWritten(track.Id, written, merge.Kept);
                // Файл изменили только мы — проверка папок не должна счесть трек изменённым (и сбросить анализ). Чужие правки,
                // которых медиатека ещё не видела, она обязана заметить: тогда дата остаётся прежней.
                if (row.FileSize == source.Size && LibraryStamp(row.FileModified, source) && FileStamp.Read(row.FilePath) == ours)
                    r.SetFileStamp(track.Id, Unix(ours.ModifiedUtc), ours.Size);
            }).ConfigureAwait(false);
        }

        // Подтверждение — по самому файлу: до этого отметка «теги отстают» остаётся.
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            var (now, version) = await ReadAsync(track).ConfigureAwait(false);
            var done = await library.Run<(bool Done, CueMerge? Merge)>(r =>
            {
                // Правка тегов идёт в этой же очереди базы: пока мы здесь, файл меняет только чужая программа.
                if (r.TrackById(track.Id) is not { } row) return (true, null);
                if (FileStamp.Read(row.FilePath) != version) return (false, null);
                var after = r.MergeFileCues(track.Id, now, version, track.Duration);
                if (after.Dispute == null && !now.Differs(after.Target, after.Kept)) r.ConfirmTags(track.Id);
                return (true, after);
            }).ConfigureAwait(false);
            if (!done.Done) continue;
            changed(done.Merge?.Changed ?? 0);
            if (done.Merge is { Dispute: null } m) AppLog.Info($"Метки записаны в файл трека #{track.Id}: {m.Cues.Count}");
            return done.Merge;
        }
        throw new FileChangedException();
    }

    private static double Unix(DateTime utc) => new DateTimeOffset(utc).ToUnixTimeMilliseconds() / 1000.0;
    private static bool LibraryStamp(double? stored, FileStamp file) => Core.Library.LibrarySyncPlanner.DatesMatch(stored, Unix(file.ModifiedUtc), requireBoth: true);
}
