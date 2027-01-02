using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core.DJ;

namespace Donskikh.App;

/// <summary>
/// Панель hot cue и петель над плеером — как <c>CuePadsView</c> на Mac (пэды контроллера Serato):
/// пустой пэд — поставить метку здесь, занятый — перейти и играть; правый щелчок — переставить, имя, цвет, удалить;
/// петли: начало/конец вручную, автопетля 1–32 доли, ½ и ×2, вкл/выкл, Beat Jump «◀ шаг ▶», 4 ячейки сохранённых петель.
/// </summary>
public sealed class CuePadsPanel : StackPanel
{
    public const int SavedLoopSlots = 4;
    private readonly PlayerController _player;
    private readonly Func<string, string, Task<string?>> _askName;
    private readonly Button[] _hot = new Button[CuePoint.SlotCount];
    private readonly Button[] _loops = new Button[SavedLoopSlots];
    private readonly Button _in, _out, _toggle, _jumpStep, _dispute;

    public CuePadsPanel(PlayerController player, Func<string, string, Task<string?>> askName)
    {
        _player = player;
        _askName = askName;
        Orientation = Orientation.Horizontal;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        Spacing = 10;
        for (var i = 0; i < _hot.Length; i++) _hot[i] = Pad(CueKind.Hot, i);
        _dispute = Small("≠", L.T("Метки изменены и в Serato, и в плеере — выбрать"), () => _ = AskAsync());
        _dispute.Background = Brushes.DarkOrange;
        _dispute.IsVisible = false;
        Children.Add(Block("HOT CUE", [.. _hot, _dispute], 4));
        Children.Add(Divider());
        _in = Small("", L.T("Начало петли (I)"), () => _player.MarkLoopIn(), "IconLoopIn");
        _out = Small("", L.T("Конец петли (O)"), () => _player.MarkLoopOut(), "IconLoopOut");
        _toggle = Small("", L.T("Петля вкл/выкл (L)"), () => _player.ToggleLoop(), "IconRepeat");
        var loop = new List<Control> { _in, _out, _toggle };
        foreach (var beats in new[] { 1, 2, 4, 8, 16, 32 })
            loop.Add(Small(beats.ToString(), L.F("Автопетля: {0}", MainWindow.Plural(beats, "доля", "доли", "долей")), () => _player.AutoLoop(beats)));
        loop.Add(Small("½", L.T("Петля вдвое короче (−)"), () => _player.ResizeLoop(0.5)));
        loop.Add(Small("×2", L.T("Петля вдвое длиннее (=)"), () => _player.ResizeLoop(2)));
        Children.Add(Block(L.T("Петля"), loop, 3));
        Children.Add(Divider());
        // Beat Jump (Mac 1.1.12): «◀ шаг ▶» — прыжок на шаг долей назад/вперёд, шаг выбирается и запоминается.
        _jumpStep = Small("4", L.T("Шаг Beat Jump"), () => { });
        _jumpStep.Classes.Add("mark");
        var steps = new MenuFlyout();
        foreach (var step in PlayerController.BeatJumpSteps)
        {
            var item = new MenuItem { Header = MainWindow.Plural(step, "доля", "доли", "долей") };
            item.Click += (_, _) => _player.BeatJumpBeats = step;
            steps.Items.Add(item);
        }
        _jumpStep.Flyout = steps;
        Children.Add(Block("BEAT JUMP", [Small("◀", L.T("Beat Jump назад ([)"), () => _player.BeatJump(-_player.BeatJumpBeats)), _jumpStep,
            Small("▶", L.T("Beat Jump вперёд (])"), () => _player.BeatJump(_player.BeatJumpBeats))], 3));
        Children.Add(Divider());
        for (var i = 0; i < _loops.Length; i++) _loops[i] = Pad(CueKind.Loop, i);
        Children.Add(Block(L.T("Сохранённые петли"), _loops, 4));
        _player.CuesChanged += Refresh;
        _player.Changed += Refresh;
        Refresh();
    }

    /// <summary>Узкое окно (от 960 точек) — кнопки уже, чтобы панель помещалась без прокрутки.</summary>
    internal void Fit(double width)
    {
        var narrow = width > 0 && width < 1080;
        Spacing = narrow ? 7 : 10;
        foreach (var b in _hot) b.Width = narrow ? 40 : 52;
        foreach (var b in _loops) b.Width = narrow ? 34 : 42;
    }

    public void Detach()
    {
        _player.CuesChanged -= Refresh;
        _player.Changed -= Refresh;
    }

    private static IBrush Brush(string hex) =>
        uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var v)
            ? new SolidColorBrush(Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v)) : Brushes.Gray;

    /// <summary>Подписанный блок кнопок (Mac CuePadsView): мелкая подпись сверху, кнопки под ней.</summary>
    private static StackPanel Block(string title, IEnumerable<Control> buttons, double spacing)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, Height = 30 };
        row.Children.AddRange(buttons);
        return new StackPanel
        {
            Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children = { new TextBlock { Classes = { "dim" }, Text = title.ToUpper(), FontSize = 8, FontWeight = FontWeight.SemiBold }, row },
        };
    }

    private Button Pad(CueKind kind, int slot)
    {
        var button = new Button
        {
            Classes = { "pad" }, Width = kind == CueKind.Hot ? 52 : 42, VerticalAlignment = VerticalAlignment.Center,
        };
        button.Click += (_, _) => { if (kind == CueKind.Hot) _player.TriggerHotCue(slot); else _player.TriggerSavedLoop(slot); };
        button.ContextMenu = new ContextMenu();
        button.ContextMenu.Opening += (_, _) => BuildMenu(button.ContextMenu, button, kind, slot);
        return button;
    }

    private void BuildMenu(ContextMenu menu, Control anchor, CueKind kind, int slot)
    {
        menu.Items.Clear();
        var cue = _player.Cue(kind, slot);
        void Add(ItemsControl parent, string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            parent.Items.Add(item);
        }
        if (kind == CueKind.Hot) Add(menu, cue == null ? L.T("Поставить здесь") : L.T("Переставить сюда"), () => _player.SetHotCue(slot));
        if (cue == null) return;
        Add(menu, L.T("Переименовать…"), async () =>
        {
            if (await _askName(L.T("Имя метки"), cue.Name ?? "") is { } name) _player.UpdateCue(kind, slot, name, cue.Color);
        });
        // Окошко с цветными кружками, а не подменю с кодами (как на Mac 1.1.15).
        Add(menu, L.T("Цвет…"), () => CueColorPalette.ShowAt(anchor, cue.DisplayColor, hex => _player.UpdateCue(kind, slot, cue.Name, hex)));
        menu.Items.Add(new Separator());
        Add(menu, L.T("Удалить"), () => _player.DeleteCue(kind, slot));
    }

    private static Button Small(string title, string tip, Action action, string? icon = null)
    {
        var button = new Button { Classes = { "padsmall" }, Content = title, VerticalAlignment = VerticalAlignment.Center };
        if (icon != null) button.Content = new PathIcon { Data = (Geometry?)Application.Current?.FindResource(icon), Width = 13, Height = 13 };
        ToolTip.SetTip(button, tip);
        Avalonia.Automation.AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => action();
        return button;
    }

    private static Border Divider() => new()
    {
        Width = 1, Height = 44, Background = (IBrush?)Application.Current?.FindResource("FillHigh"), VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>Идёт петля или поставлено её начало — цвет петли; иначе — обычный вид из стилей.</summary>
    private static void Lit(Button button, bool on)
    {
        if (on) { button.Background = Brush(CuePoint.LoopColor); button.Foreground = Brushes.White; }
        else { button.ClearValue(Button.BackgroundProperty); button.ClearValue(Button.ForegroundProperty); }
    }

    private void Refresh()
    {
        var loaded = _player.IsLoaded && _player.CurrentTrack != null;
        IsEnabled = loaded;
        Opacity = loaded ? 1 : 0.5;
        for (var i = 0; i < _hot.Length; i++) Show(_hot[i], CueKind.Hot, i);
        for (var i = 0; i < _loops.Length; i++) Show(_loops[i], CueKind.Loop, i);
        _dispute.IsVisible = _player.Dispute != null;
        _jumpStep.Content = _player.BeatJumpBeats.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var looping = _player.ActiveLoop != null;
        Lit(_toggle, looping);
        Lit(_in, _player.LoopIn != null);
    }

    private async Task AskAsync()
    {
        if (_player.Dispute is not { } dispute || _player.LoadedTrack is not { } track || TopLevel.GetTopLevel(this) is not Window owner) return;
        var choice = await ChoiceWindow.Show(owner, L.T("Какие метки оставить?"),
            L.F("Трек «{0}»: эти метки изменены и в Serato, и в плеере.", track.Title) + "\n\n" + Describe(dispute),
            [L.T("Решить позже"), L.T("Из файла (Serato)"), L.T("Из плеера")]);
        if (choice is 1 or 2) await _player.ResolveDisputeAsync(track, dispute, keepPlayer: choice == 2);
    }

    /// <summary>Все спорные кнопки и чем именно отличаются стороны (Codex §135: одинаковые с виду версии не выбрать).</summary>
    internal static string Describe(CueDispute dispute)
    {
        var lines = dispute.Cells.OrderBy(c => c.Key.Kind).ThenBy(c => c.Key.Slot).Select(c =>
        {
            var (cell, v) = (c.Key, c.Value);
            var (player, file) = (Side(v.Player), Side(v.FileCue));
            if (player == file) (player, file) = (Side(v.Player, exact: true), Side(v.FileCue, exact: true));
            var line = cell.Kind == CueKind.Hot ? L.F("Метка {0} — в плеере: {1}; в файле: {2}", cell.Slot + 1, player, file)
                : L.F("Петля {0} — в плеере: {1}; в файле: {2}", cell.Slot + 1, player, file);
            return v.IsBeyondEnd ? line + " " + L.T("(за концом трека: в плеере её не будет видно)") : line;
        });
        return string.Join("\n", lines);
    }

    private static string Side(CuePoint? cue, bool exact = false)
    {
        if (cue == null) return L.T("нет метки");
        string Time(double s) => TimeSpan.FromSeconds(Math.Round(Math.Max(s, 0), exact ? 3 : 2)).ToString(exact ? @"m\:ss\.fff" : @"m\:ss\.ff", System.Globalization.CultureInfo.InvariantCulture);
        var text = Time(cue.Start) + (cue.End is { } end ? "–" + Time(end) : "");
        if (cue.Name is { Length: > 0 } name) text += $" «{name}»";
        if (exact && cue.Kind == CueKind.Hot) text += " " + L.F("цвет {0}", cue.DisplayColor);
        return text;
    }

    private void Show(Button button, CueKind kind, int slot)
    {
        var cue = _player.Cue(kind, slot);
        var label = kind == CueKind.Hot ? $"{slot + 1}" : $"L{slot + 1}";
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = cue?.Name ?? label, FontSize = 10, FontWeight = FontWeight.Bold, TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center, Foreground = cue == null ? Brushes.Gray : Brushes.White,
        });
        if (cue != null)
        {
            var t = TimeSpan.FromSeconds(Math.Max(0, cue.Start));
            stack.Children.Add(new TextBlock
            {
                Text = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss"), FontSize = 8,
                HorizontalAlignment = HorizontalAlignment.Center, Foreground = Brushes.White, Opacity = 0.85,
            });
        }
        button.Content = stack;
        if (cue == null) { button.ClearValue(Button.BackgroundProperty); button.ClearValue(Button.BorderThicknessProperty); }
        else { button.Background = Brush(cue.DisplayColor); button.BorderThickness = new Thickness(0); }
        ToolTip.SetTip(button, (kind, cue) switch
        {
            (CueKind.Hot, null) => L.F("Поставить метку {0} здесь (клавиша {1})", slot + 1, slot + 1),
            (CueKind.Hot, _) => L.F("Перейти к метке {0} (клавиша {1}, Shift+{2} — удалить)", slot + 1, slot + 1, slot + 1),
            (_, null) => L.F("Сохранить текущую петлю в ячейку {0}", slot + 1),
            _ => L.F("Включить сохранённую петлю {0}", slot + 1),
        });
    }
}
