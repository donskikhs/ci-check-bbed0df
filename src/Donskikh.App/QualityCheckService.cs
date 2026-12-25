using Donskikh.Audio.Analysis;
using Donskikh.Core;
using Donskikh.Core.Models;
using Donskikh.Core.Sound;

namespace Donskikh.App;

/// <summary>
/// Проверка качества по спектру в фоне — перенос <c>QualityCheckService.swift</c>: по команде для выбранных треков или,
/// с галочкой «Проверять качество при анализе», для только что проанализированных без итога. Не больше двух файлов сразу,
/// с пониженным приоритетом — звук и окно важнее. Итог хранится только в медиатеке и пишется, если ни запись, ни файл
/// не сменились за время чтения.
/// </summary>
public sealed class QualityCheckService(LibraryService library)
{
    public sealed record Progress(int Processed, int Total, string Title);

    /// <param name="Failed">Файл на месте, но звук не прочитан.</param>
    /// <param name="Unavailable">Файла сейчас нет (диск отключён) — проверится в следующий раз.</param>
    /// <param name="Changed">Источник сменился за время проверки — итог не записан.</param>
    /// <param name="ByCommand">Проверяли по команде, а не только «при анализе».</param>
    public sealed record Summary(int Checked = 0, int Suspicious = 0, int Failed = 0, int Unavailable = 0, int Changed = 0,
        bool ByCommand = false, bool Cancelled = false);

    private abstract record Outcome
    {
        /// <param name="Read">Каким был файл, по которому получен итог.</param>
        public sealed record Measured(QualityResult Result, SoundFileState Read) : Outcome;
        public sealed record Unavailable : Outcome;
        public sealed record Changed : Outcome;
        public sealed record Failed(string Message) : Outcome;
        public sealed record Cancelled : Outcome;
    }

    /// <summary>Файлов одновременно: два, как на Mac; на слабом процессоре — один.</summary>
    public static readonly int Concurrency = Environment.ProcessorCount > 2 ? 2 : 1;

    private readonly object _lock = new();
    private readonly Queue<(IReadOnlyList<long> Ids, bool OnlyUnchecked)> _requests = new();
    private CancellationTokenSource? _cts;
    private Task? _runner;
    private bool _automaticPaused;

    /// <summary>Ход (null — проверка закончена). Из фонового потока.</summary>
    public event Action<Progress?>? ProgressChanged;
    /// <summary>Записан итог этого трека. Из фонового потока.</summary>
    public event Action<long>? TrackChecked;
    public event Action<Summary>? Finished;

    /// <summary>Сама проверка файла; в тестах подменяется.</summary>
    public Func<Track, CancellationToken, QualityResult> Measure { get; set; } = (t, ct) =>
        QualityReader.Check(t.AudioPath, t.CueStart, t.CueEnd, t.Duration, t.IsLosslessFormat, t.DeclaredKbps, ct);

    public bool IsRunning { get { lock (_lock) return _runner != null; } }
    public Progress? Current { get; private set; }
    public Summary? LastSummary { get; private set; }

    /// <summary>
    /// Проверку «при анализе» остановили кнопкой: новые проанализированные треки не добавляются, пока не попросят проверить
    /// вручную или снова не включат галочку — иначе анализ тут же запускал бы остановленную проверку снова.
    /// </summary>
    public bool IsAutomaticPaused { get { lock (_lock) return _automaticPaused; } }

    /// <summary>Задача текущего прохода (для тестов и закрытия окна).</summary>
    public Task Completion { get { lock (_lock) return _runner ?? Task.CompletedTask; } }

    /// <summary>Выбранные треки — заново, даже если уже проверены. Пока идёт проверка, добавляются в её очередь.</summary>
    public void Check(IEnumerable<long> trackIds) => Enqueue(trackIds, onlyUnchecked: false);

    /// <summary>Режим «при анализе»: проверяются только треки без итога.</summary>
    public void CheckUnchecked(IEnumerable<long> trackIds) => Enqueue(trackIds, onlyUnchecked: true);

    public void ResumeAutomatic() { lock (_lock) _automaticPaused = false; }

    public void Cancel()
    {
        lock (_lock)
        {
            _requests.Clear();
            if (_runner != null) _automaticPaused = true;
            _cts?.Cancel();
        }
    }

    private void Enqueue(IEnumerable<long> trackIds, bool onlyUnchecked)
    {
        var ids = trackIds.Distinct().ToList();
        if (ids.Count == 0) return;
        lock (_lock)
        {
            if (!onlyUnchecked) _automaticPaused = false;
            else if (_automaticPaused) return;
            _requests.Enqueue((ids, onlyUnchecked));
            if (_runner == null) Start();
        }
    }

    /// <summary>Под замком.</summary>
    private void Start()
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _runner = Task.Run(() => RunAsync(token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var summary = new Summary();
        var waiting = new Queue<Track>();
        var running = new List<Task<(Track Track, Outcome Outcome)>>();
        int processed = 0, total = 0;
        try
        {
            while (true)
            {
                // Новые заказы (анализ прислал треки) — в ту же очередь, ход не начинается заново.
                while (NextRequest(ct) is { } request)
                {
                    var added = await LoadAsync(request.Ids, request.OnlyUnchecked, waiting);
                    summary = summary with { ByCommand = summary.ByCommand || !request.OnlyUnchecked };
                    total += added;
                    if (added > 0) Report(new Progress(processed, total, Current?.Title ?? waiting.Peek().Title));
                }
                while (running.Count < Concurrency && !ct.IsCancellationRequested && waiting.TryDequeue(out var next))
                    running.Add(StartMeasure(next, ct));
                if (running.Count == 0) break;
                var done = await Task.WhenAny(running);
                running.Remove(done);
                var (track, outcome) = await done;
                summary = await SaveAsync(track, outcome, summary);
                Report(new Progress(++processed, total, track.Title));
            }
        }
        catch (Exception ex) { AppLog.Error("Проверка качества остановлена", ex); }
        summary = summary with { Cancelled = ct.IsCancellationRequested };
        AppLog.Info($"Качество проверено: {summary.Checked}, подозрительных {summary.Suspicious}, ошибок {summary.Failed}, " +
                    $"недоступно {summary.Unavailable}, сменилось {summary.Changed}{(summary.Cancelled ? ", остановлено" : "")}");
        LastSummary = summary;
        Current = null;
        try
        {
            ProgressChanged?.Invoke(null);
            Finished?.Invoke(summary);
        }
        finally
        {
            lock (_lock)
            {
                _runner = null;
                _cts?.Dispose();
                _cts = null;
                if (_requests.Count > 0) Start(); // заказ пришёл после отмены или в самом конце
            }
        }
    }

    private (IReadOnlyList<long> Ids, bool OnlyUnchecked)? NextRequest(CancellationToken ct)
    {
        lock (_lock) return !ct.IsCancellationRequested && _requests.TryDequeue(out var request) ? request : null;
    }

    /// <summary>Свежие записи (трек мог смениться после выделения), без пропавших и без тех, что уже ждут. Возвращает, сколько добавлено.</summary>
    private async Task<int> LoadAsync(IReadOnlyList<long> ids, bool onlyUnchecked, Queue<Track> waiting)
    {
        try
        {
            var byId = (await library.Run(r => r.TracksByIds(ids))).ToDictionary(t => t.Id);
            var queued = waiting.Select(t => t.Id).ToHashSet();
            var added = 0;
            foreach (var id in ids) // в порядке выделения
            {
                if (!byId.TryGetValue(id, out var track) || track.IsMissing || (onlyUnchecked && track.Quality != null) || !queued.Add(id)) continue;
                waiting.Enqueue(track);
                added++;
            }
            return added;
        }
        catch (Exception ex)
        {
            AppLog.Error("Очередь проверки качества не прочитана", ex);
            return 0;
        }
    }

    /// <summary>Чтение и спектр — в своём потоке с пониженным приоритетом (у потоков пула он общий со всеми).</summary>
    private Task<(Track, Outcome)> StartMeasure(Track track, CancellationToken ct)
    {
        var done = new TaskCompletionSource<(Track, Outcome)>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() => done.SetResult((track, Evaluate(track, Measure, ct))))
        {
            IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Проверка качества",
        }.Start();
        return done.Task;
    }

    private static Outcome Evaluate(Track track, Func<Track, CancellationToken, QualityResult> measure, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested) return new Outcome.Cancelled();
            if (SoundFileState.Of(track) is not { } before) return new Outcome.Unavailable();
            var result = measure(track, ct);
            if (ct.IsCancellationRequested) return new Outcome.Cancelled();
            return SoundFileState.Of(track) == before ? new Outcome.Measured(result, before) : new Outcome.Changed();
        }
        catch (OperationCanceledException) { return new Outcome.Cancelled(); }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return new Outcome.Cancelled();
            // Файл пропал во время чтения, занят или нет доступа — это временно (как у анализа).
            return ex.GetType() == typeof(IOException) || ex is UnauthorizedAccessException or DirectoryNotFoundException or FileNotFoundException
                ? new Outcome.Unavailable() : new Outcome.Failed(ex.Message);
        }
    }

    private async Task<Summary> SaveAsync(Track track, Outcome outcome, Summary summary)
    {
        switch (outcome)
        {
            case Outcome.Measured { Result: var result, Read: var read }:
                try
                {
                    // Пока итог ждал очереди базы, файл могли заменить, а запись о нём ещё прежняя: сверка — прямо перед записью.
                    if (!await library.Run(r => SoundFileState.Of(track) == read && r.SaveQuality(track, result))) return summary with { Changed = summary.Changed + 1 };
                }
                catch (Exception ex)
                {
                    AppLog.Error("Качество не записано", ex);
                    return summary with { Failed = summary.Failed + 1 };
                }
                TrackChecked?.Invoke(track.Id);
                return summary with
                {
                    Checked = summary.Checked + 1,
                    Suspicious = summary.Suspicious + (result.Verdict == QualityVerdict.Suspicious ? 1 : 0),
                };
            case Outcome.Changed:
                return summary with { Changed = summary.Changed + 1 };
            case Outcome.Unavailable:
                return summary with { Unavailable = summary.Unavailable + 1 };
            case Outcome.Failed { Message: var message }:
                AppLog.Info($"Качество не проверено: {Path.GetFileName(track.FilePath)}: {message}");
                return summary with { Failed = summary.Failed + 1 };
            default:
                return summary;
        }
    }

    private void Report(Progress progress)
    {
        Current = progress;
        ProgressChanged?.Invoke(progress);
    }
}
