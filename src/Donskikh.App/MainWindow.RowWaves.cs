using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.DJ;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Столбец «Волна» в обычной таблице (просьба тестера 15.12, как в rekordbox и Serato): мини-волна трека с его метками
/// и петлями. По умолчанию выключен: «Вид → Волна и метки в списке» или правый щелчок по заголовку. Щелчок — прослушка с этого места.
/// Волна берётся из общего кэша (нет — строится в фоне по очереди), метки видимых строк — одним запросом.
/// </summary>
public partial class MainWindow
{
    internal const string WaveColumn = "wave";
    private readonly Dictionary<long, IReadOnlyList<CuePoint>> _rowCues = [];
    private readonly HashSet<MiniWaveView> _wavesWantingCues = [];
    private bool _rowCuesQueued;

    private static IDataTemplate WaveTemplate() => new FuncDataTemplate<TrackRow>((_, _) =>
    {
        var wave = new MiniWaveView
        {
            Height = 22, Margin = new Avalonia.Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center, LoadDelayMs = 120,
            Bars = Avalonia.Application.Current?.FindResource("TextSecondary") as Avalonia.Media.IBrush,
            Accent = Avalonia.Application.Current?.FindResource("Accent") as Avalonia.Media.IBrush,
        };
        void Update()
        {
            if (TopLevel.GetTopLevel(wave) is MainWindow window) wave.Show(window, (wave.DataContext as TrackRow)?.Track);
        }
        wave.AttachedToVisualTree += (_, _) => Update();
        wave.DataContextChanged += (_, _) => Update();
        wave.WaveTapped += fraction =>
        {
            if (TopLevel.GetTopLevel(wave) is MainWindow window && wave.Track is { } track) window.PreviewFromTable(track, fraction);
        };
        return wave;
    });

    private void PreviewFromTable(Core.Models.Track track, double fraction)
    {
        if (_player == null || track.IsMissing) return;
        EnsurePreviewHooked();
        _lastFraction = fraction;
        _player.PreviewAt(track, fraction);
    }

    internal bool WaveColumnOn => !_hiddenColumns.Contains(WaveColumn);

    /// <summary>Показать или скрыть столбец «Волна» (меню «Вид»; то же — правый щелчок по заголовку таблицы).</summary>
    internal void SetWaveColumn(bool on)
    {
        if (on) _hiddenColumns.Remove(WaveColumn); else _hiddenColumns.Add(WaveColumn);
        ApplyColumnVisibility();
        SaveColumns();
    }

    /// <summary>Метки строке: из памяти, иначе — одним запросом на все строки, показанные за этот проход.</summary>
    internal void RequestRowCues(MiniWaveView wave)
    {
        if (wave.Track is not { } track) return;
        if (_rowCues.TryGetValue(track.Id, out var known)) { wave.SetMarks(known); return; }
        _wavesWantingCues.Add(wave);
        if (_rowCuesQueued) return;
        _rowCuesQueued = true;
        Dispatcher.UIThread.Post(() => _ = LoadRowCuesAsync(), DispatcherPriority.Background);
    }

    private async Task LoadRowCuesAsync()
    {
        _rowCuesQueued = false;
        var waves = _wavesWantingCues.ToList();
        _wavesWantingCues.Clear();
        if (_library == null || _closing) return;
        var ids = waves.Select(w => w.Track?.Id).OfType<long>().Distinct().Where(id => !_rowCues.ContainsKey(id)).ToList();
        var generation = _rowCuesGeneration;
        if (ids.Count > 0)
        {
            Dictionary<long, IReadOnlyList<CuePoint>> found;
            try { found = await _library.Run(r => r.Cues(ids)); }
            catch (Exception ex) { AppLog.Warn($"Метки строк не прочитаны: {ex.Message}"); return; }
            if (generation == _rowCuesGeneration)
                foreach (var id in ids) _rowCues[id] = found.GetValueOrDefault(id) ?? [];
        }
        foreach (var wave in waves)
            if (wave.Track is { } track && _rowCues.TryGetValue(track.Id, out var cues)) wave.SetMarks(cues);
    }

    internal int RowCuesCached => _rowCues.Count;
    private int _rowCuesGeneration;

    /// <summary>Метки могли измениться (поставили, удалили, импорт, анализ) — видимые строки перечитываются.</summary>
    internal void InvalidateRowCues()
    {
        _rowCuesGeneration++;
        _rowCues.Clear();
        foreach (var wave in _liveWaves.ToList()) RequestRowCues(wave);
    }
}
