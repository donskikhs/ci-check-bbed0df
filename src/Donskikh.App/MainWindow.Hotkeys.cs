using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.App;

/// <summary>Горячие клавиши (глобальные, как на Mac) и системная панель медиа Windows с медиаклавишами.</summary>
public partial class MainWindow
{
    private const string KeyHotkeys = "win.hotkeys";
    private HotkeySettings _hotkeySettings = new();
    private GlobalHotkeys? _hotkeys;
    private MediaControls? _media;
    private byte[]? _artworkBytes;
    private (long? Id, bool Playing, bool Loaded) _mediaShown = (-1, false, false);
    private float _volumeBeforeHotkeyMute = 0.8f;

    internal HotkeySettings Hotkeys => _hotkeySettings;

    private async Task SetupHotkeysAsync()
    {
        if (_library == null) return;
        _hotkeySettings = HotkeySettings.FromJson(await _library.Run(r => r.Setting(KeyHotkeys)));
        // W6 (14.12): тесты и обход окон забирали системные сочетания и панель «Сейчас играет» у настоящего плеера
        // («Горячие клавиши заняты другой программой» в fmts.log, all.log). Сценарные запуски их не регистрируют.
        if (IsScriptedRun)
        {
            AppLog.Info("Сценарный запуск: системные сочетания и панель медиа не регистрируются");
            return;
        }
        _hotkeys = new GlobalHotkeys(action => Dispatcher.UIThread.Post(() => PerformHotkey(action)));
        _media = new MediaControls(button => Dispatcher.UIThread.Post(() => PerformMediaButton(button)));
        ApplyHotkeys();
    }

    internal void ApplyHotkeys()
    {
        _hotkeys?.Apply(_hotkeySettings.GlobalEnabled
            ? _hotkeySettings.Bindings.Where(b => b.Value.IsValidGlobal).ToDictionary() : new Dictionary<HotkeyAction, KeyCombo>());
        if (_media != null) _media.IsEnabled = _hotkeySettings.MediaKeysEnabled;
    }

    /// <summary>Сочетание из нажатия; одни модификаторы — null.</summary>
    internal static KeyCombo? ComboOf(KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return null;
        var mods = HotkeyModifiers.None;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) mods |= HotkeyModifiers.Control;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) mods |= HotkeyModifiers.Alt;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) mods |= HotkeyModifiers.Shift;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Meta)) mods |= HotkeyModifiers.Win;
        return new KeyCombo(e.Key.ToString(), mods);
    }

    private Key? _heldKey;

    /// <summary>
    /// Клавиша без Ctrl, назначенная в настройках (чат 24.12): работает, пока открыто окно плеера, и важнее
    /// встроенной. true — выполнена. В поле ввода не зовётся.
    /// </summary>
    internal bool HandleWindowHotkey(KeyEventArgs e)
    {
        if (ComboOf(e) is not { IsValidInWindow: true } combo || _hotkeySettings.ActionUsing(combo) is not { } action) return false;
        var repeated = _heldKey == e.Key;
        _heldKey = e.Key;
        if (!repeated || action.Repeats()) PerformHotkey(action); // держат клавишу — трек не добавится в очередь десять раз
        return true;
    }

    /// <summary>Клавишу отпустили или окно ушло на задний план — следующее нажатие снова первое.</summary>
    internal void TrackHeldKeys(Window window)
    {
        window.AddHandler(KeyUpEvent, (_, e) => { if (e.Key == _heldKey) _heldKey = null; }, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.Deactivated += (_, _) => _heldKey = null;
    }

    /// <summary>Выбранные в списке треки — следующими или в конец очереди; список — того окна, что на экране.</summary>
    private void QueueSelection(PlayerController player, bool next)
    {
        if (_compact == null && _source is TrackSource.Downloads && _downloads?.Selected() is { Count: > 0 } files)
        {
            _ = QueueDownloadedAsync(files, next); // файл ещё не в медиатеке
            return;
        }
        QueueTracks(player, (_compact != null ? _compact.Panel?.SelectedTracks() ?? [] : SelectedTracks()).Where(t => !t.IsMissing).ToList(), next);
    }

    private void QueueTracks(PlayerController player, IReadOnlyList<Track> tracks, bool next)
    {
        void Say(string text) { StatusText.Text = text; _compact?.Panel?.ShowNote(text); }
        if (tracks.Count == 0) { Say(L.T("Выберите трек в списке")); return; }
        if (next) player.PlayNext(tracks); else player.AddToQueue(tracks);
        var what = tracks.Count == 1 ? $"«{tracks[0].DisplayTitle}»" : Plural(tracks.Count, "трек", "трека", "треков");
        Say(next ? L.F("Следующим: {0}", what) : L.F("В конец очереди: {0}", what));
    }

    internal void SaveHotkeys(HotkeySettings settings)
    {
        _hotkeySettings = settings;
        _ = _library?.Run(r => r.SetSetting(KeyHotkeys, settings.ToJson()));
        ApplyHotkeys();
    }

    private MidiMappingWindow? _midiWindow;

    /// <summary>
    /// Окно настройки — одно (Mac 1.1.15: запись сочетания — по одной): уже открыто — выходит на передний план,
    /// второе такое же не открывается, и две записи сразу не идут.
    /// </summary>
    private void ShowSingle<T>(ref T? field, Func<T> create) where T : Window
    {
        if (field is { IsVisible: true } open) { open.Activate(); return; }
        var window = create();
        field = window;
        window.Show(WindowOwner.Visible(this));
    }

    private void UpdateMediaControls(bool force = false)
    {
        if (_media == null || _player == null) return;
        var track = _player.CurrentTrack;
        var state = (track?.Id, _player.IsPlaying, _player.IsLoaded);
        if (!force && state == _mediaShown) return;
        _mediaShown = state;
        _media.Update(track?.DisplayTitle, track?.DisplayArtist, track?.Album, _artworkBytes, _player.IsPlaying, _player.IsLoaded && track != null);
    }

    private void PerformMediaButton(MediaControls.Button button)
    {
        if (_player == null || !GateOpen) return;
        switch (button)
        {
            // «Играть» и «Пауза» системной панели — явные команды: без пропуска повторов (Mac 1.1.13).
            case MediaControls.Button.Play when !_player.IsPlaying: TogglePlayPause("панель медиа: играть"); break;
            case MediaControls.Button.Pause when _player.IsPlaying: TogglePlayPause("панель медиа: пауза"); break;
            case MediaControls.Button.Next: _player.Next(); break;
            case MediaControls.Button.Previous: _player.Previous(); break;
            case MediaControls.Button.Stop: _player.Stop(); break;
        }
    }

    /// <summary>Действие горячей клавиши — как <c>perform(_:)</c> в AppModel+Hotkeys на Mac.</summary>
    internal void PerformHotkey(HotkeyAction action)
    {
        AppLog.Info($"Горячая клавиша: {action}");
        if (_player is not { } p || !GateOpen) return;
        switch (action)
        {
            case HotkeyAction.PlayPause: TogglePlayPause("горячая клавиша", debounce: true); break;
            case HotkeyAction.Next: p.Next(); break;
            case HotkeyAction.Previous: p.Previous(); break;
            case HotkeyAction.Stop: p.Stop(); break;
            case HotkeyAction.SeekForward: p.SeekBy(HotkeySettings.SeekStep); break;
            case HotkeyAction.SeekBackward: p.SeekBy(-HotkeySettings.SeekStep); break;
            case HotkeyAction.VolumeUp: VolumeSlider.Value = Math.Min(1, p.Volume + HotkeySettings.VolumeStep); break;
            case HotkeyAction.VolumeDown: VolumeSlider.Value = Math.Max(0, p.Volume - HotkeySettings.VolumeStep); break;
            case HotkeyAction.Mute:
                if (p.Volume > 0) { _volumeBeforeHotkeyMute = p.Volume; VolumeSlider.Value = 0; }
                else VolumeSlider.Value = _volumeBeforeHotkeyMute;
                break;
            case HotkeyAction.PlaySelectedNext: QueueSelection(p, next: true); break;
            case HotkeyAction.QueueSelected: QueueSelection(p, next: false); break;
            case HotkeyAction.ToggleAutomix: ToggleAutomix(); break;
            case HotkeyAction.ToggleFavorite:
                if (p.CurrentTrack is { } t) _ = ChangeAsync(r => r.SetFavorite([t.Id], !t.IsFavorite));
                break;
            case HotkeyAction.ToggleShuffle: p.Shuffle = !p.Shuffle; break;
            case HotkeyAction.CycleRepeat: p.Repeat = p.Repeat.Next(); break;
            case HotkeyAction.ShowPlayer:
                if (_compact != null) ShowFull(); else { Show(); WindowState = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState; Activate(); }
                break;
            case HotkeyAction.MiniPlayer:
                if (_compact != null) ShowFull(); else ShowCompact(CompactMode.Mini);
                break;
        }
    }
}
