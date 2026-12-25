using System.Text.Json;
using System.Text.Json.Nodes;

namespace Donskikh.Core.DJ;

/// <summary>Действие, которое можно назначить на кнопку или ручку любого MIDI-контроллера (перенос Mac 1.1.12–1.1.13).</summary>
public enum AssignableAction
{
    PlayPause, PreviousTrack, NextTrack,
    HotCue1, HotCue2, HotCue3, HotCue4, HotCue5, HotCue6, HotCue7, HotCue8,
    SavedLoop1, SavedLoop2, SavedLoop3, SavedLoop4,
    BeatJumpBack, BeatJumpForward, BeatJumpSmaller, BeatJumpLarger,
    AutoLoop, Reloop, LoopIn, LoopOut, LoopHalf, LoopDouble,
    ToggleAutomix, ToggleQuantize, ToggleMute,
    Volume, Browse, BrowseUp, BrowseDown, PlaySelected,
}

public static class AssignableActions
{
    /// <summary>Имя в JSON — как на Mac (camelCase rawValue): назначения переносимы и понятны обеим версиям.</summary>
    public static string Key(this AssignableAction a) { var n = a.ToString(); return char.ToLowerInvariant(n[0]) + n[1..]; }

    public static AssignableAction? FromKey(string key) =>
        Enum.GetValues<AssignableAction>().Cast<AssignableAction?>().FirstOrDefault(a => a!.Value.Key() == key);

    /// <summary>Группа для окна назначений (ключ перевода).</summary>
    public static string Group(this AssignableAction a) => a switch
    {
        <= AssignableAction.NextTrack => "Воспроизведение",
        <= AssignableAction.SavedLoop4 => "Метки и сохранённые петли",
        <= AssignableAction.BeatJumpLarger => "Beat Jump",
        <= AssignableAction.LoopDouble => "Петли",
        <= AssignableAction.ToggleMute => "Функции",
        _ => "Громкость и список",
    };

    public static int? HotCueSlot(this AssignableAction a) => a is >= AssignableAction.HotCue1 and <= AssignableAction.HotCue8 ? a - AssignableAction.HotCue1 : null;
    public static int? SavedLoopSlot(this AssignableAction a) => a is >= AssignableAction.SavedLoop1 and <= AssignableAction.SavedLoop4 ? a - AssignableAction.SavedLoop1 : null;

    /// <summary>Название (русский ключ перевода; «{0}» — номер метки или петли).</summary>
    public static (string Key, int? Number) Title(this AssignableAction a) => a.HotCueSlot() is { } h ? ("Метка {0}", h + 1)
        : a.SavedLoopSlot() is { } l ? ("Сохранённая петля {0}", l + 1)
        : (a switch
        {
            AssignableAction.PlayPause => "Играть / пауза", AssignableAction.PreviousTrack => "Предыдущий трек",
            AssignableAction.NextTrack => "Следующий трек", AssignableAction.BeatJumpBack => "Прыжок назад",
            AssignableAction.BeatJumpForward => "Прыжок вперёд", AssignableAction.BeatJumpSmaller => "Шаг прыжка меньше",
            AssignableAction.BeatJumpLarger => "Шаг прыжка больше", AssignableAction.AutoLoop => "Петля на 4 доли / выход",
            AssignableAction.Reloop => "Петля вкл/выкл", AssignableAction.LoopIn => "Начало петли", AssignableAction.LoopOut => "Конец петли",
            AssignableAction.LoopHalf => "Петля вдвое короче", AssignableAction.LoopDouble => "Петля вдвое длиннее",
            AssignableAction.ToggleAutomix => "Автосведение вкл/выкл", AssignableAction.ToggleQuantize => "Метки точно на долю",
            AssignableAction.ToggleMute => "Без звука", AssignableAction.Volume => "Громкость (ручка или фейдер)",
            AssignableAction.Browse => "Ход по списку (энкодер)", AssignableAction.BrowseUp => "Список: вверх",
            AssignableAction.BrowseDown => "Список: вниз", _ => "Играть выбранный",
        }, null);

    /// <summary>Непрерывное действие (значение ручки), а не нажатие.</summary>
    public static bool IsContinuous(this AssignableAction a) => a is AssignableAction.Volume or AssignableAction.Browse;

    /// <summary>
    /// Действие для сообщения назначенного элемента. Кнопки — по нажатию (нота со скоростью &gt; 0 или CC ≥ 64);
    /// громкость — CC 0…127; энкодер — относительный CC (1…63 вперёд, 65…127 назад).
    /// </summary>
    public static ControllerAction? ToControllerAction(this AssignableAction a, MidiMessage m)
    {
        var isCC = m.Kind == 0xB0;
        switch (a)
        {
            case AssignableAction.Volume: return isCC ? new ControllerAction.Volume(m.Data2 / 127.0) : null;
            case AssignableAction.Browse:
                if (!isCC) return m.IsPress ? new ControllerAction.Browse(1) : null;
                return m.Data2 is 0 or 64 ? null : new ControllerAction.Browse(m.Data2 < 64 ? m.Data2 : m.Data2 - 128);
        }
        if (!(isCC ? m.Data2 >= 64 : m.IsPress)) return null;
        if (a.HotCueSlot() is { } h) return new ControllerAction.HotCue(h);
        if (a.SavedLoopSlot() is { } l) return new ControllerAction.SavedLoop(l);
        return a switch
        {
            AssignableAction.PlayPause => new ControllerAction.Play(),
            AssignableAction.PreviousTrack => new ControllerAction.PreviousTrack(),
            AssignableAction.NextTrack => new ControllerAction.NextTrack(),
            AssignableAction.BeatJumpBack => new ControllerAction.BeatJumpBack(),
            AssignableAction.BeatJumpForward => new ControllerAction.BeatJumpForward(),
            AssignableAction.BeatJumpSmaller => new ControllerAction.BeatJumpSmaller(),
            AssignableAction.BeatJumpLarger => new ControllerAction.BeatJumpLarger(),
            AssignableAction.AutoLoop => new ControllerAction.AutoLoop(),
            AssignableAction.Reloop => new ControllerAction.Reloop(),
            AssignableAction.LoopIn => new ControllerAction.LoopIn(),
            AssignableAction.LoopOut => new ControllerAction.LoopOut(),
            AssignableAction.LoopHalf => new ControllerAction.LoopHalf(),
            AssignableAction.LoopDouble => new ControllerAction.LoopDouble(),
            AssignableAction.ToggleAutomix => new ControllerAction.ToggleAutomix(),
            AssignableAction.ToggleQuantize => new ControllerAction.ToggleQuantize(),
            AssignableAction.ToggleMute => new ControllerAction.ToggleMute(),
            AssignableAction.BrowseUp => new ControllerAction.Browse(-1),
            AssignableAction.BrowseDown => new ControllerAction.Browse(1),
            AssignableAction.PlaySelected => new ControllerAction.PlaySelected(),
            _ => null,
        };
    }
}

/// <summary>Элемент контроллера: устройство, тип сообщения (0x90 — нота/кнопка, 0xB0 — CC/ручка), канал и номер.</summary>
public sealed record MidiBinding(string Device, byte Kind, byte Channel, byte Number)
{
    public static MidiBinding? From(MidiMessage m, string device) =>
        m.Kind == 0xB0 || m.Kind == 0x90 && m.IsPress ? new MidiBinding(device, (byte)m.Kind, (byte)m.Channel, m.Data1) : null;

    public bool SameControl(MidiBinding o) => Kind == o.Kind && Channel == o.Channel && Number == o.Number;

    /// <summary>То же устройство (по имени; пустое — любое) и элемент; «отпускание» ноты (0x80) — та же кнопка.</summary>
    public bool Matches(MidiMessage m, string device)
    {
        var kind = m.Kind == 0x80 ? 0x90 : m.Kind;
        return kind == Kind && m.Channel == Channel && m.Data1 == Number && (Device.Length == 0 || Device == device);
    }

    /// <summary>Ключ перевода «Кнопка {0}, канал {1}» / «Ручка {0}, канал {1}».</summary>
    public (string Key, int Number, int Channel) Title => (Kind == 0xB0 ? "Ручка {0}, канал {1}" : "Кнопка {0}, канал {1}", Number, Channel + 1);
}

/// <summary>
/// Свои назначения (JSON в настройках, формат как на Mac: <c>{"bindings": {"playPause": {...}}}</c>). Назначения
/// действий, которых эта версия не знает (из более новой), хранятся и записываются обратно как есть (Codex 61.4).
/// </summary>
public sealed class UserMidiMapping
{
    public Dictionary<AssignableAction, MidiBinding> Bindings { get; } = [];
    private readonly Dictionary<string, JsonNode> _unknown = [];

    public static UserMidiMapping FromJson(string? json)
    {
        var map = new UserMidiMapping();
        if (string.IsNullOrWhiteSpace(json)) return map;
        try
        {
            if (JsonNode.Parse(json)?["bindings"] is not JsonObject bindings) return map;
            foreach (var (name, node) in bindings)
            {
                if (node == null) continue;
                if (AssignableActions.FromKey(name) is { } action && Parse(node) is { } binding) map.Bindings[action] = binding;
                else map._unknown[name] = node.DeepClone();
            }
        }
        catch (JsonException) { }
        return map;
    }

    private static MidiBinding? Parse(JsonNode node)
    {
        try
        {
            return new MidiBinding(node["device"]?.GetValue<string>() ?? "", (byte)(node["kind"]?.GetValue<int>() ?? 0),
                (byte)(node["channel"]?.GetValue<int>() ?? 0), (byte)(node["number"]?.GetValue<int>() ?? 0));
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return null; }
    }

    public string ToJson()
    {
        var bindings = new JsonObject();
        foreach (var (name, node) in _unknown) bindings[name] = node.DeepClone();
        foreach (var (action, b) in Bindings)
            bindings[action.Key()] = new JsonObject { ["device"] = b.Device, ["kind"] = b.Kind, ["channel"] = b.Channel, ["number"] = b.Number };
        return new JsonObject { ["bindings"] = bindings }.ToJsonString();
    }

    /// <summary>Назначить: тот же элемент того же устройства снимается с прежнего действия.</summary>
    public void Assign(MidiBinding binding, AssignableAction action)
    {
        foreach (var other in Bindings.Where(kv => kv.Value.SameControl(binding) && kv.Value.Device == binding.Device).Select(kv => kv.Key).ToList())
            Bindings.Remove(other);
        Bindings[action] = binding;
    }

    public (AssignableAction Action, MidiBinding Binding)? Match(MidiMessage m, string device) =>
        Bindings.Where(kv => kv.Value.Matches(m, device)).Select(kv => ((AssignableAction, MidiBinding)?)(kv.Key, kv.Value)).FirstOrDefault();
}
