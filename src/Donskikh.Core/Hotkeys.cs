using System.Text.Json;
using System.Text.Json.Serialization;

namespace Donskikh.Core;

/// <summary>Действие горячей клавиши — как <c>HotkeyAction</c> на Mac (строки JSON те же).</summary>
public enum HotkeyAction
{
    PlayPause, Next, Previous, Stop, Fade, SeekForward, SeekBackward, VolumeUp, VolumeDown, Mute,
    PlaySelectedNext, QueueSelected,
    ToggleAutomix, ToggleFavorite, ToggleShuffle, CycleRepeat, ShowPlayer, MiniPlayer,
}

public static class HotkeyActions
{
    public static readonly HotkeyAction[] All = Enum.GetValues<HotkeyAction>();

    public static string Key(this HotkeyAction a) => char.ToLowerInvariant(a.ToString()[0]) + a.ToString()[1..];

    public static string Title(this HotkeyAction a) => a switch
    {
        HotkeyAction.PlayPause => Localizer.T("Воспроизвести / пауза"),
        HotkeyAction.Next => Localizer.T("Следующий трек"),
        HotkeyAction.Previous => Localizer.T("Предыдущий трек"),
        HotkeyAction.Stop => Localizer.T("Остановить"),
        HotkeyAction.Fade => Localizer.T("Фейд: плавно остановить"),
        HotkeyAction.SeekForward => Localizer.T("Вперёд на 10 секунд"),
        HotkeyAction.SeekBackward => Localizer.T("Назад на 10 секунд"),
        HotkeyAction.VolumeUp => Localizer.T("Громче"),
        HotkeyAction.VolumeDown => Localizer.T("Тише"),
        HotkeyAction.Mute => Localizer.T("Без звука / вернуть звук"),
        HotkeyAction.PlaySelectedNext => Localizer.T("Выбранный трек — следующим"),
        HotkeyAction.QueueSelected => Localizer.T("Выбранный трек — в конец очереди"),
        HotkeyAction.ToggleAutomix => Localizer.T("Автосведение вкл/выкл"),
        HotkeyAction.ToggleFavorite => Localizer.T("В избранное / убрать"),
        HotkeyAction.ToggleShuffle => Localizer.T("Перемешивание вкл/выкл"),
        HotkeyAction.CycleRepeat => Localizer.T("Режим повтора"),
        HotkeyAction.ShowPlayer => Localizer.T("Показать плеер"),
        _ => Localizer.T("Мини-плеер / полный плеер"),
    };

    public static string Group(this HotkeyAction a) => a switch
    {
        <= HotkeyAction.SeekBackward => Localizer.T("Воспроизведение"),
        <= HotkeyAction.Mute => Localizer.T("Громкость"),
        <= HotkeyAction.QueueSelected => Localizer.T("Очередь"),
        <= HotkeyAction.CycleRepeat => Localizer.T("Режимы"),
        _ => Localizer.T("Окна"),
    };

    /// <summary>Удерживать клавишу имеет смысл: громкость и перемотка. Остальное — один раз на нажатие.</summary>
    public static bool Repeats(this HotkeyAction a) =>
        a is HotkeyAction.VolumeUp or HotkeyAction.VolumeDown or HotkeyAction.SeekForward or HotkeyAction.SeekBackward;
}

/// <summary>Модификаторы сочетания (значения — как у RegisterHotKey в Windows).</summary>
[Flags]
public enum HotkeyModifiers { None = 0, Alt = 1, Control = 2, Shift = 4, Win = 8 }

/// <summary>Сочетание клавиш: имя клавиши (как в Avalonia: «Space», «Right», «M», «F5») и модификаторы.</summary>
public sealed record KeyCombo([property: JsonPropertyName("key")] string Key, [property: JsonPropertyName("modifiers")] HotkeyModifiers Modifiers)
{
    /// <summary>Глобальное сочетание должно быть с Ctrl или Win, либо F-клавиша (иначе перехватит обычный ввод).</summary>
    [JsonIgnore]
    public bool IsValidGlobal => Key.Length >= 2 && Key[0] == 'F' && int.TryParse(Key[1..], out _) ||
                                 Modifiers.HasFlag(HotkeyModifiers.Control) || Modifiers.HasFlag(HotkeyModifiers.Win);

    /// <summary>
    /// Одна клавиша (или с Shift, Alt) — только в окне плеера: на всю систему её занимать нельзя, она нужна для ввода.
    /// Клавиши, которыми ходят по списку и правят его, не отдаются.
    /// </summary>
    [JsonIgnore]
    public bool IsValidInWindow => !IsValidGlobal && Key.Length > 0 && Key is not ("None" or "Escape" or "Tab" or "Return" or "Enter"
        or "Up" or "Down" or "Home" or "End" or "PageUp" or "Prior" or "PageDown" or "Next" or "Delete" or "Back"
        or "ImeProcessed" or "DeadCharProcessed" or "System" or "CapsLock" or "Capital" or "NumLock" or "Scroll" or "Apps");

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
        parts.Add(Key switch
        {
            "Right" => "→", "Left" => "←", "Up" => "↑", "Down" => "↓", "Space" => Localizer.T("Пробел"),
            "OemComma" => ",", "OemPeriod" => ".", "OemMinus" => "−", "OemPlus" => "=", "OemOpenBrackets" => "[", "OemCloseBrackets" => "]",
            "OemSemicolon" => ";", "OemQuotes" => "'", "OemQuestion" => "/", "OemTilde" => "`", "OemPipe" => "\\",
            _ when Key.Length == 2 && Key[0] == 'D' && char.IsDigit(Key[1]) => Key[1..],
            _ => Key,
        });
        return string.Join("+", parts);
    }
}

/// <summary>Настройки горячих клавиш — как <c>HotkeySettings</c> на Mac: глобальные сочетания и медиаклавиши.</summary>
public sealed record HotkeySettings
{
    public const double VolumeStep = 0.05;
    public const double SeekStep = 10;

    public bool GlobalEnabled { get; init; } = true;
    public bool MediaKeysEnabled { get; init; } = true;
    public IReadOnlyDictionary<HotkeyAction, KeyCombo> Bindings { get; init; } = DefaultBindings;

    private const HotkeyModifiers CtrlAlt = HotkeyModifiers.Control | HotkeyModifiers.Alt;

    /// <summary>По умолчанию — Ctrl+Alt+… (на Mac — ⌃⌥…).</summary>
    public static readonly IReadOnlyDictionary<HotkeyAction, KeyCombo> DefaultBindings = new Dictionary<HotkeyAction, KeyCombo>
    {
        [HotkeyAction.PlayPause] = new("Space", CtrlAlt),
        [HotkeyAction.Next] = new("Right", CtrlAlt),
        [HotkeyAction.Previous] = new("Left", CtrlAlt),
        [HotkeyAction.SeekForward] = new("Right", CtrlAlt | HotkeyModifiers.Shift),
        [HotkeyAction.SeekBackward] = new("Left", CtrlAlt | HotkeyModifiers.Shift),
        [HotkeyAction.VolumeUp] = new("Up", CtrlAlt),
        [HotkeyAction.VolumeDown] = new("Down", CtrlAlt),
        [HotkeyAction.Mute] = new("M", CtrlAlt),
        [HotkeyAction.ToggleAutomix] = new("A", CtrlAlt),
        [HotkeyAction.ToggleFavorite] = new("L", CtrlAlt),
        [HotkeyAction.ShowPlayer] = new("P", CtrlAlt),
    };

    /// <summary>Действие, которому уже назначено сочетание (кроме <paramref name="except"/>).</summary>
    public HotkeyAction? ActionUsing(KeyCombo combo, HotkeyAction? except = null) =>
        HotkeyActions.All.Where(a => a != except && Bindings.TryGetValue(a, out var c) && c == combo).Select(a => (HotkeyAction?)a).FirstOrDefault();

    /// <summary>Назначить сочетание; если оно было у другого действия — снять там (возвращается это действие).</summary>
    public (HotkeySettings Settings, HotkeyAction? Previous) Assign(KeyCombo? combo, HotkeyAction action)
    {
        var bindings = new Dictionary<HotkeyAction, KeyCombo>(Bindings);
        HotkeyAction? previous = null;
        if (combo == null) bindings.Remove(action);
        else
        {
            previous = ActionUsing(combo, action);
            if (previous is { } p) bindings.Remove(p);
            bindings[action] = combo;
        }
        return (this with { Bindings = bindings }, previous);
    }

    public string ToJson() => JsonSerializer.Serialize(new Stored(GlobalEnabled, MediaKeysEnabled,
        Bindings.ToDictionary(kv => kv.Key.Key(), kv => kv.Value)));

    public static HotkeySettings FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(json);
            if (stored == null) return new();
            var bindings = new Dictionary<HotkeyAction, KeyCombo>();
            foreach (var (key, combo) in stored.Bindings ?? [])
                if (HotkeyActions.All.FirstOrDefault(a => a.Key() == key) is var action && action.Key() == key && combo?.Key is { Length: > 0 })
                    bindings[action] = combo;
            return new HotkeySettings { GlobalEnabled = stored.GlobalEnabled, MediaKeysEnabled = stored.MediaKeysEnabled, Bindings = bindings };
        }
        catch (JsonException) { return new(); }
    }

    private sealed record Stored(
        [property: JsonPropertyName("globalEnabled")] bool GlobalEnabled,
        [property: JsonPropertyName("mediaKeysEnabled")] bool MediaKeysEnabled,
        [property: JsonPropertyName("bindings")] Dictionary<string, KeyCombo>? Bindings);
}
