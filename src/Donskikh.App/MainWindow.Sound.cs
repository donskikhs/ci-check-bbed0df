using Donskikh.Audio;
using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>Звук в окне: эквалайзер, расчёт громкости (ReplayGain), границы воспроизведения, индикатор уровня.</summary>
public partial class MainWindow
{
    private EqualizerWindow? _equalizerWindow;
    private bool _loudnessRunning;

    private void OnEqualizer(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => OpenEqualizer();

    internal void OpenEqualizer()
    {
        if (_player == null) return;
        if (_equalizerWindow != null) { _equalizerWindow.Activate(); return; }
        _equalizerWindow = new EqualizerWindow(_player);
        _equalizerWindow.Closed += (_, _) => _equalizerWindow = null;
        _equalizerWindow.Show(WindowOwner.Visible(this));
    }

    private async Task<string> LoudnessStatsAsync()
    {
        if (_library == null) return "";
        var all = _all;
        var tagged = all.Count(t => t.RgTrackGain != null || t.RgAlbumGain != null);
        var calculated = all.Count(t => t.ReplayGainIsCalculated);
        var failed = all.Count(t => t.ReplayGain == null && t.RgCalcError != null);
        var waiting = (await _library.Run(r => r.TracksNeedingLoudness(all))).Count;
        return L.F("С тегами ReplayGain: {0}. Рассчитано плеером: {1}. Не удалось рассчитать: {2}. Ждут расчёта: {3}.", tagged, calculated, failed, waiting);
    }

    /// <summary>
    /// Расчёт громкости (EBU R128) для треков без тегов ReplayGain — в фоне, файлы читаются вне очереди базы;
    /// альбомное значение — по всем трекам альбома вместе (как на Mac).
    /// </summary>
    internal EqualizerWindow? EqualizerWindowInstance => _equalizerWindow;

    internal async Task CalculateLoudnessAsync(IProgress<string> progress)
    {
        if (_library == null || _loudnessRunning) return;
        _loudnessRunning = true;
        try
        {
            var all = _all;
            var tracks = await _library.Run(r => r.TracksNeedingLoudness(all));
            if (tracks.Count == 0) { progress.Report(L.T("Все треки уже с громкостью.")); return; }
            var items = tracks.Select(t => new ReplayGainCalculator.Item(t.Id, t.AudioPath, t.CueStart, t.CueEnd,
                t.Album is { Length: > 0 } a ? (t.AlbumArtist ?? t.Artist ?? "") + "\u001F" + a : null)).ToList();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var done = new Progress<int>(n => progress.Report(L.F("Расчёт громкости: {0} из {1}…", n, items.Count)));
            var results = await Task.Run(() => ReplayGainCalculator.Calculate(items, done));
            await _library.Run(r =>
            {
                foreach (var x in results) r.SetCalculatedReplayGain(x.Id, x.TrackGain, x.TrackPeak, x.AlbumGain, x.AlbumPeak, x.Error);
            });
            AppLog.Info($"Громкость рассчитана: {results.Count(r => r.Error == null)} из {results.Count} — {watch.ElapsedMilliseconds} мс");
            await ReloadAsync();
            progress.Report(L.F("Готово: рассчитано {0} из {1}.", results.Count(r => r.Error == null), results.Count));
            StatusText.Text = L.F("Громкость рассчитана для {0}.", Plural(results.Count(r => r.Error == null), "трека", "треков", "треков"));
        }
        finally
        {
            _loudnessRunning = false;
        }
    }

    /// <summary>«Границы и метки…» (Mac 1.1.14): границы и hot cue на увеличенной волне; сохранение одной транзакцией.</summary>
    private async Task EditBoundsAsync(Track track)
    {
        if (_library == null || _player == null) return;
        var cues = await _library.Run(r => r.Cues(track.Id));
        var window = BoundsCuesWindow.Create(track, _player, cues, async () =>
        {
            var b = await Task.Run(() => SilenceDetector.Find(track.AudioPath, track.CueStart, track.CueEnd));
            return b == null ? null : (b.Start, b.End);
        }, _player.WithStructure(track).MixStructure);
        var result = await window.ShowDialog<BoundsCuesWindow.Result?>(WindowOwner.Visible(this));
        if (result == null) return;
        await ApplyBoundsAndCuesAsync(track, result, cues);
    }

    /// <param name="known">Метки, с которыми окно открылось: появившиеся позже (Serato, контроллер) сохранение не удаляет.</param>
    internal async Task ApplyBoundsAndCuesAsync(Track track, BoundsCuesWindow.Result result, IReadOnlyList<Core.DJ.CuePoint>? known = null)
    {
        if (_library == null) return;
        try
        {
            var writeTags = _player?.WritesCueTags(track) == true;
            var saved = _library.Run(r => r.SaveBoundsAndHotCues(track.Id, result.Start, result.End, result.HotCues, track.Duration, result.Structure, known, writeTags));
            // До ожидания: плеер могут закрыть, пока база занята, — выход должен знать об этой правке.
            _player?.CuesChanging(track, saved);
            await saved;
            await ReloadAsync();
        }
        catch (ArgumentException)
        {
            StatusText.Text = L.T("Метка вне трека — ничего не сохранено.");
            return;
        }
        _player?.CuesEditedFor(track);
        if (result.Structure != null) _player?.StructureEdited(track.Id, result.Structure);
        StatusText.Text = result.Start == null && result.End == null
            ? L.F("«{0}» играет целиком; меток: {1}.", track.Title, result.HotCues.Count)
            : L.F("«{0}»: звучит с {1} до {2}; меток: {3}.", track.Title, BoundsWindow.Format(result.Start ?? 0),
                result.End is { } e ? BoundsWindow.Format(e) : L.T("конца"), result.HotCues.Count);
    }

    private void UpdateLevelMeter()
    {
        if (_player == null) return;
        var (rl, rr, pl, pr) = _player.Levels;
        LevelMeter.Update(rl, rr, pl, pr);
    }
}
