using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Файл уходит в Корзину: плеер его отпускает. На Mac играющий трек доигрывает, Windows открытый файл убрать не даёт —
/// поэтому звук переходит к следующему треку, а если файл всё же остался, продолжается с того же места.
/// </summary>
public sealed partial class PlayerController
{
    private string? _previewFile;
    private (Track Track, double Position, bool Playing)? _released;

    private static bool Uses(TrashItem item, Track? track) =>
        track != null && (item.Rows.Any(r => r.Id == track.Id) || IsFile(item, track.AudioPath));

    private static bool IsFile(TrashItem item, string path) =>
        FolderPath.SameEntry(item.DiskPath, path) || item.Rows.Any(r => FolderPath.SameEntry(r.SoundPath, path));

    /// <summary>Этот файл сейчас в деке (играет или на паузе).</summary>
    internal bool HasLoaded(TrashItem item) => _service.IsLoaded && Uses(item, LoadedTrack);

    internal async Task ReleaseFileAsync(TrashItem item)
    {
        if (item.Kind == TrashItemKind.CueSheet) return;
        if (_preview is { } preview && new[] { _previewFile, _previewLoaded }.OfType<string>().Any(f => IsFile(item, f)))
        {
            StopPreview();
            _previewFile = _previewLoaded = null;
            await Task.Run(preview.Release);
        }
        if (_disposed) return; // плеер закрыт: деки свои файлы уже отпустили
        if (_service.TransitionProgress != null && (Uses(item, LoadedTrack) || Uses(item, _prepared?.Track)))
        {
            // Идёт сведение: оно заканчивается сразу, дальше — как с обычным играющим треком.
            _service.FinishTransitionNow();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background); // OnTransitionFinished
        }
        else if (_preparingMix || Uses(item, _prepared?.Track)) CancelPreparedMix();
        _service.ClearNext();
        if (Uses(item, CurrentTrack)) _waveformCts?.Cancel();
        if (!HasLoaded(item)) return;
        _released = (LoadedTrack!, _service.Position.TotalSeconds, IsPlaying);
        AppLog.Info($"Корзина: плеер отпускает «{_released.Value.Track.Title}»");
        await Task.Run(_service.Release);
        Changed?.Invoke();
    }

    /// <summary>Файл ушёл (<paramref name="gone"/>) или остался на месте.</summary>
    internal void FileReleased(bool gone)
    {
        if (_released is not { } was) return;
        _released = null;
        if (_disposed) return; // выход: следующий трек в закрытый плеер не грузим
        if (_service.IsLoaded) return; // пока файл уходил, человек включил другой трек
        if (!gone)
        {
            if (LoadPaused(was.Track, was.Position) && was.Playing) _service.Play();
        }
        else if (was.Playing && !StopsAtTrackEnd && _queue.NextIndex(automatic: false) is { } next)
        {
            _queue.MoveTo(next);
            PlayIndex(next, +1); // ушедшие файлы пропускает
            return;
        }
        Changed?.Invoke();
    }

    /// <summary>Записи удалены: их треки уходят из очереди, в том числе текущий, если его файл отпущен.</summary>
    internal void TrashFinished(IReadOnlySet<long> removed)
    {
        if (CurrentTrack is { } current && removed.Contains(current.Id) && !_service.IsLoaded)
        {
            var count = _queue.Tracks.Count;
            var from = _queue.CurrentIndex!.Value;
            var rest = Enumerable.Range(1, count - 1).Select(i => (from + i) % count).Where(i => !removed.Contains(_queue.Tracks[i].Id)).ToList();
            if (rest.Count == 0)
            {
                _queue.Clear();
                _loadedTrack = null;
                _waveformCts?.Cancel();
                CurrentWaveform = null;
                WaveformChanged?.Invoke(null);
            }
            else
            {
                _queue.MoveTo(rest[0]);
                LoadPaused(_queue.Tracks[rest[0]], 0);
            }
        }
        _queue.RemoveTracks(removed);
        PrepareNext();
        Changed?.Invoke();
        SaveSnapshot();
    }

    private bool LoadPaused(Track track, double position)
    {
        if (track.IsMissing || !File.Exists(track.AudioPath)) return false;
        try
        {
            var (start, end) = Segment(track);
            _service.Load(track.AudioPath, Tag(_queue.CurrentIndex ?? 0, track), start, end, GainFor(track), waitForOutput: false);
            _loadedTrack = track;
            if (position > 0) _service.Position = TimeSpan.FromSeconds(position);
            ReloadCues();
            LoadWaveform(track);
            PrepareNext();
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Трек не открыт ({track.FilePath}): {ex.Message}");
            return false;
        }
    }
}
