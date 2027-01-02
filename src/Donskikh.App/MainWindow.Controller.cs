using Avalonia.Controls;
using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.DJ;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>DJ-контроллер Pioneer DDJ-XP2: действия пэдов и кнопок, подсветка, ход по списку треков (как AppModel+Controller на Mac).</summary>
public partial class MainWindow
{
    private const string KeyController = "win.midiController";
    private ControllerService? _controller;
    private DispatcherTimer? _lightTimer;
    private List<MidiMessage>? _lights;
    private bool _controllerEnabled = true;
    private float _volumeBeforeMute = 0.8f;

    internal ControllerService? Controller => _controller;

    private async Task SetupControllerAsync()
    {
        if (_library == null) return;
        _controllerEnabled = await _library.Run(r => r.Setting(KeyController)) != "0";
        await LoadMidiMappingAsync();
        if (_controllerEnabled) StartController();
    }

    private void StartController()
    {
        if (_controller != null) return;
        _controller = new ControllerService();
        _controller.MessageReceived += OnControllerMessage;
        _controller.ConnectionChanged += name => Dispatcher.UIThread.Post(() => ControllerConnectionChanged(name));
        _controller.Start();
    }

    private void StopController()
    {
        if (_controller == null) return;
        _controller.MessageReceived -= OnControllerMessage;
        _controller.Stop(last: XP2Mapping.Lights(XP2Mapping.LightState.Off));
        _controller = null;
        ControllerConnectionChanged(null);
    }

    private void AddControllerMenu(ItemCollection menu)
    {
        var item = new MenuItem { Header = L.T("Подключать MIDI-контроллеры"), ToggleType = MenuItemToggleType.CheckBox, IsChecked = _controllerEnabled };
        item.Click += (_, _) =>
        {
            _controllerEnabled = !_controllerEnabled;
            _ = _library?.Run(r => r.SetSetting(KeyController, _controllerEnabled ? "1" : "0"));
            if (_controllerEnabled) StartController(); else StopController();
        };
        menu.Add(item);
        var mapping = new MenuItem { Header = L.T("Свои назначения MIDI…") };
        mapping.Click += (_, _) =>
        {
            if (!_controllerEnabled) { _controllerEnabled = true; _ = _library?.Run(r => r.SetSetting(KeyController, "1")); StartController(); }
            ShowSingle(ref _midiWindow, () => new MidiMappingWindow(this));
        };
        menu.Add(mapping);
        menu.Add(new MenuItem
        {
            IsEnabled = false,
            Header = !_controllerEnabled ? L.T("Выключено")
                : _controller?.ConnectedName is { } name ? L.F("Подключён: {0}", name) : L.T("Контроллер не найден — подключите DDJ-XP2 по USB"),
        });
    }

    private void ControllerConnectionChanged(string? name)
    {
        _lightTimer?.Stop();
        _lightTimer = null;
        _lights = null;
        if (name == null) return;
        StatusText.Text = L.F("Контроллер подключён: {0}", name);
        // Подсветка следует за плеером: 8 раз в секунду шлём только изменившееся.
        _lightTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(125) };
        _lightTimer.Tick += (_, _) => UpdateControllerLights();
        _lightTimer.Start();
        UpdateControllerLights();
    }

    internal XP2Mapping.LightState ControllerLightState()
    {
        var cues = _player?.Cues ?? [];
        return new XP2Mapping.LightState(
            cues.Where(c => c.Kind == CueKind.Hot).GroupBy(c => c.Slot).ToDictionary(g => g.Key, g => XP2Mapping.PadColor(g.First().DisplayColor)),
            cues.Where(c => c.Kind == CueKind.Loop).GroupBy(c => c.Slot).ToDictionary(g => g.Key, g => XP2Mapping.PadColor(g.First().DisplayColor)),
            _player?.ActiveLoop != null, _player?.Automix.IsEnabled == true, _player?.QuantizeCues == true, _player?.Volume == 0);
    }

    private DateTime _lightsFullSent;

    /// <summary>
    /// Подсветка: изменения — сразу, а раз в 2 с — вся целиком (Mac 1.1.12: контроллер сам гасит подсветку, и
    /// постоянные пэды — управление, Beat Jump — оставались тёмными, если слать только изменения).
    /// </summary>
    private void UpdateControllerLights()
    {
        if (_controller == null) return;
        var current = XP2Mapping.Lights(ControllerLightState());
        var full = DateTime.UtcNow - _lightsFullSent > TimeSpan.FromSeconds(2);
        var changes = full ? current : XP2Mapping.Changes(_lights, current);
        if (full) _lightsFullSent = DateTime.UtcNow;
        _lights = current;
        if (changes.Count > 0) _controller.Send(changes);
    }

    // ── Свои назначения MIDI (Mac 1.1.12–1.1.13: любой контроллер, 35 действий) ──

    private const string KeyUserMapping = "win.midiUserMapping";
    internal UserMidiMapping MidiMapping { get; private set; } = new();
    /// <summary>Ждём нажатия для этого действия («Назначить»).</summary>
    internal AssignableAction? MidiLearnTarget { get; set; }
    /// <summary>Последний тронутый элемент (подсказка в окне назначений).</summary>
    internal event Action<string>? MidiControlTouched;
    private (MidiBinding Binding, DateTime At)? _learnCooldown;
    private readonly Dictionary<string, byte> _ccLevels = [];

    private async Task LoadMidiMappingAsync()
    {
        if (_library == null) return;
        MidiMapping = UserMidiMapping.FromJson(await _library.Run(r => r.Setting(KeyUserMapping)));
    }

    internal void SaveMidiMapping()
    {
        var json = MidiMapping.ToJson();
        _ = _library?.Run(r => r.SetSetting(KeyUserMapping, json));
    }

    private void OnControllerMessage(string device, MidiMessage message) =>
        Dispatcher.UIThread.Post(() => HandleController(device, message));

    /// <summary>Сообщение: назначение (если ждём нажатия), своё назначение, затем (только у XP2) готовая раскладка.</summary>
    internal void HandleController(string device, MidiMessage message)
    {
        if (MidiBinding.From(message, device) is { } binding)
        {
            var (key, number, channel) = binding.Title;
            MidiControlTouched?.Invoke($"{device}: {L.F(key, number, channel)}");
            if (MidiLearnTarget is { } target)
            {
                // Ручка шлёт поток значений: назначается по первому, остальные этого поворота не выполняются.
                MidiMapping.Assign(binding, target);
                MidiLearnTarget = null;
                _learnCooldown = (binding, DateTime.UtcNow);
                SaveMidiMapping();
                AppLog.Info($"Контроллер: «{target.Key()}» назначено {device} {binding.Kind:X2}/{binding.Channel}/{binding.Number}");
                return;
            }
        }
        if (_learnCooldown is { } c && DateTime.UtcNow - c.At < TimeSpan.FromSeconds(0.6) && c.Binding.Matches(message, device)) return;
        if (ControllerActionFor(device, message) is { } action) PerformController(action);
    }

    /// <summary>
    /// Действие: своё назначение, иначе раскладка XP2. Ручка (CC) на кнопочном действии срабатывает один раз при
    /// переходе через середину (64) вверх — соседние 64, 65 не переключают дважды (Codex 61.4).
    /// </summary>
    internal ControllerAction? ControllerActionFor(string device, MidiMessage message)
    {
        if (MidiMapping.Match(message, device) is { } m)
        {
            if (message.Kind == 0xB0 && !m.Action.IsContinuous())
            {
                var id = $"{device}/{message.Channel}/{message.Data1}";
                var previous = _ccLevels.GetValueOrDefault(id);
                _ccLevels[id] = message.Data2;
                if (!(previous < 64 && message.Data2 >= 64)) return null;
            }
            return m.Action.ToControllerAction(message);
        }
        return device.Contains(XP2Mapping.DeviceName, StringComparison.OrdinalIgnoreCase) ? XP2Mapping.Action(message) : null;
    }

    internal void PerformController(ControllerAction action)
    {
        if (!GateOpen) return; // до подтверждения дона контроллер ничего не делает (аудит 08.12)
        if (_player is not { } p) return;
        if (action is not (ControllerAction.Browse or ControllerAction.Volume)) AppLog.Info($"Контроллер: {action}");
        var hasTrack = p.CurrentTrack != null && p.IsLoaded;
        switch (action)
        {
            case ControllerAction.HotCue(var slot) when hasTrack: p.TriggerHotCue(slot); break;
            case ControllerAction.DeleteHotCue(var slot) when hasTrack: p.DeleteCue(CueKind.Hot, slot); break;
            case ControllerAction.SavedLoop(var slot) when hasTrack: p.TriggerSavedLoop(slot); break;
            case ControllerAction.DeleteSavedLoop(var slot) when hasTrack: p.DeleteCue(CueKind.Loop, slot); break;
            case ControllerAction.BeatJump(var beats) when hasTrack: p.BeatJump(beats); break;
            case ControllerAction.BeatJumpBack when hasTrack: p.BeatJump(-p.BeatJumpBeats); break;
            case ControllerAction.BeatJumpForward when hasTrack: p.BeatJump(p.BeatJumpBeats); break;
            case ControllerAction.BeatJumpSmaller: p.BeatJumpStep(-1); break;
            case ControllerAction.BeatJumpLarger: p.BeatJumpStep(+1); break;
            case ControllerAction.BeatLoop(var beats) when hasTrack: p.AutoLoop(beats); break;
            case ControllerAction.AutoLoop when hasTrack:
                if (p.ActiveLoop != null) p.ExitLoop(); else p.AutoLoop(4);
                break;
            case ControllerAction.Reloop when hasTrack: p.ToggleLoop(); break;
            case ControllerAction.LoopHalf when hasTrack: p.ResizeLoop(0.5); break;
            case ControllerAction.LoopDouble when hasTrack: p.ResizeLoop(2); break;
            case ControllerAction.LoopIn when hasTrack: p.MarkLoopIn(); break;
            case ControllerAction.LoopOut when hasTrack: p.MarkLoopOut(); break;
            case ControllerAction.ToggleAutomix: ToggleAutomix(); break;
            case ControllerAction.ToggleQuantize: p.SetQuantizeCues(!p.QuantizeCues); break;
            case ControllerAction.ToggleMute:
                if (p.Volume > 0) { _volumeBeforeMute = p.Volume; VolumeSlider.Value = 0; }
                else VolumeSlider.Value = _volumeBeforeMute;
                break;
            case ControllerAction.PreviousTrack when hasTrack: p.Previous(); break;
            case ControllerAction.NextTrack when hasTrack: p.Next(); break;
            // Оба пэда — «играть/пауза», как на Mac (просьба автора).
            case ControllerAction.Play or ControllerAction.Pause: TogglePlayPause("контроллер", debounce: true); break;
            case ControllerAction.Volume(var value): VolumeSlider.Value = Math.Clamp(value, 0, 1); break;
            case ControllerAction.Browse(var steps): BrowseList(steps); break;
            case ControllerAction.PlaySelected:
                if (!AlbumsShown && TrackGrid.SelectedItem is TrackRow row) PlayFromList(row); // за сеткой альбомов выделения не видно
                break;
        }
        UpdateControllerLights();
    }

    /// <summary>Энкодер: выделение по видимому списку на <paramref name="steps"/> строк, список прокручивается к нему.</summary>
    private void BrowseList(int steps)
    {
        var rows = DisplayedRows();
        if (rows.Count == 0 || AlbumsShown) return;
        var current = TrackGrid.SelectedItem is TrackRow r ? rows.ToList().IndexOf(r) : -1;
        var target = current < 0 ? (steps > 0 ? 0 : rows.Count - 1) : Math.Clamp(current + steps, 0, rows.Count - 1);
        TrackGrid.SelectedItem = rows[target];
        TrackGrid.ScrollIntoView(rows[target], null);
    }
}
