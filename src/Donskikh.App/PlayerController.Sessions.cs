using System.Diagnostics;
using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Засчитывание прослушиваний для статистики (как <c>beginSession/tickSession</c> на Mac): трек засчитывается,
/// когда прослушана половина или 4 минуты; в историю пишется, откуда он зазвучал и сколько его слушали.
/// </summary>
public sealed partial class PlayerController
{
    private ListeningSession? _session;
    private readonly Stopwatch _sessionClock = new();

    /// <summary>Засчитано новое прослушивание (обновить статистику и «Недавно воспроизведённые»).</summary>
    public event Action<long>? PlayCounted;

    private void BeginSession(Track track, string origin, string? mixMode)
    {
        FinishSession();
        _session = new ListeningSession(track.Id, track.Duration, origin, mixMode);
        _sessionClock.Restart();
    }

    /// <summary>Каждые 100 мс: прослушанное время идёт, только пока трек играет.</summary>
    private void TickSession()
    {
        var elapsed = _sessionClock.Elapsed.TotalSeconds;
        _sessionClock.Restart();
        if (_session is not { } s || !IsPlaying || LoadedTrackId != s.TrackId) return;
        if (!s.Advance(elapsed) || _library == null) return;
        var library = _library;
        var listened = s.Listened;
        _ = library.Run(r => { s.HistoryId = r.RecordPlay(s.TrackId, s.Origin, s.MixMode, listened); }).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => PlayCounted?.Invoke(s.TrackId));
            else if (t.Exception is { } error)
                AppLog.Error("Не удалось записать прослушивание", error);
        });
    }

    /// <summary>Сессия кончилась: у засчитанного прослушивания дописывается, сколько его слушали.</summary>
    private void FinishSession(bool synchronously = false)
    {
        if (_session is not { IsCounted: true } s || _library == null) { _session = null; return; }
        _session = null;
        var task = _library.Run(r => { if (s.HistoryId is { } id) r.UpdateListened(id, s.Listened); });
        if (synchronously) task.Wait(2000);
    }
}
