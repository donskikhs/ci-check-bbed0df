using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core.DJ;

namespace Donskikh.App;

/// <summary>
/// Компактная панель меток среднего плеера (как <c>CuePadsView(isCompact: true)</c> на Mac), до четырёх строк:
/// 8 цветных пэдов с именами и временем; петля «Нач. / Кон. / Петля / 1 2 4 8 16 / ½ / ×2»; Beat Jump;
/// сохранённые петли L1–L4. Какие строки видны — выбирает меню «что показывать» (<see cref="CompactPrefs"/>).
/// Пустой пэд — поставить метку здесь, занятый — перейти; правый щелчок — переставить, имя, цвет, удалить.
/// </summary>
public sealed class CompactCuePads : StackPanel
{
    private readonly PlayerController _player;
    private readonly Func<string, string, Task<string?>> _askName;
    private readonly Button[] _hot = new Button[CuePoint.SlotCount];
    private readonly Button[] _saved = new Button[CuePadsPanel.SavedLoopSlots];
    private readonly Control _hotRow, _loopRow, _jumpRow, _savedRow;
    private readonly Button _in, _toggle, _jumpStep;

    public CompactCuePads(PlayerController player, Func<string, string, Task<string?>> askName)
    {
        _player = player;
        _askName = askName;
        Spacing = 5;

        var hot = new UniformGrid { Rows = 1, Columns = CuePoint.SlotCount };
        for (var i = 0; i < _hot.Length; i++) hot.Children.Add(_hot[i] = Pad(CueKind.Hot, i));
        _hotRow = hot;

        var loop = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
        loop.Children.Add(_in = Small(L.T("Нач."), L.T("Начало петли (I)"), () => _player.MarkLoopIn()));
        loop.Children.Add(Small(L.T("Кон."), L.T("Конец петли (O)"), () => _player.MarkLoopOut()));
        loop.Children.Add(_toggle = Small(L.T("Петля"), L.T("Петля вкл/выкл (L)"), () => _player.ToggleLoop()));
        foreach (var beats in new[] { 1, 2, 4, 8, 16 })
            loop.Children.Add(Small(beats.ToString(System.Globalization.CultureInfo.InvariantCulture),
                L.F("Автопетля: {0}", MainWindow.Plural(beats, "доля", "доли", "долей")), () => _player.AutoLoop(beats)));
        loop.Children.Add(Small("½", L.T("Петля вдвое короче (−)"), () => _player.ResizeLoop(0.5)));
        loop.Children.Add(Small("×2", L.T("Петля вдвое длиннее (=)"), () => _player.ResizeLoop(2)));
        _loopRow = loop;

        var jump = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
        jump.Children.Add(new TextBlock { Text = "Beat Jump", FontSize = 10, Foreground = CompactIcons.Secondary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        jump.Children.Add(Small("◀", L.T("Beat Jump назад ([)"), () => _player.BeatJump(-_player.BeatJumpBeats)));
        _jumpStep = Small("4", L.T("Шаг Beat Jump"), () => { });
        var steps = new MenuFlyout();
        foreach (var step in PlayerController.BeatJumpSteps)
        {
            var item = new MenuItem { Header = MainWindow.Plural(step, "доля", "доли", "долей") };
            item.Click += (_, _) => _player.BeatJumpBeats = step;
            steps.Items.Add(item);
        }
        _jumpStep.Flyout = steps;
        jump.Children.Add(_jumpStep);
        jump.Children.Add(Small("▶", L.T("Beat Jump вперёд (])"), () => _player.BeatJump(_player.BeatJumpBeats)));
        _jumpRow = jump;

        var saved = new UniformGrid { Rows = 1, Columns = _saved.Length };
        for (var i = 0; i < _saved.Length; i++) saved.Children.Add(_saved[i] = Pad(CueKind.Loop, i));
        _savedRow = saved;

        Children.Add(_hotRow);
        Children.Add(_loopRow);
        Children.Add(_jumpRow);
        Children.Add(_savedRow);
        _player.CuesChanged += Refresh;
        _player.Changed += Refresh;
        Refresh();
    }

    public void Detach()
    {
        _player.CuesChanged -= Refresh;
        _player.Changed -= Refresh;
    }

    /// <summary>Показать только выбранные блоки.</summary>
    public void ApplySections(CompactPrefs prefs)
    {
        _hotRow.IsVisible = prefs.Has(CompactPrefs.Hot);
        _loopRow.IsVisible = prefs.Has(CompactPrefs.Loop);
        _jumpRow.IsVisible = prefs.Has(CompactPrefs.BeatJump);
        _savedRow.IsVisible = prefs.Has(CompactPrefs.Saved);
    }

    internal bool HotRowVisible => _hotRow.IsVisible;
    internal bool LoopRowVisible => _loopRow.IsVisible;
    internal bool SavedRowVisible => _savedRow.IsVisible;
    internal Button HotPad(int slot) => _hot[slot];

    private Button Pad(CueKind kind, int slot)
    {
        var button = new Button
        {
            Height = kind == CueKind.Hot ? 30 : 26, Margin = new Thickness(2, 0), Padding = new Thickness(1),
            CornerRadius = new CornerRadius(5), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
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

    private static Button Small(string title, string tip, Action action)
    {
        var button = new Button
        {
            Content = title, FontSize = 11, FontWeight = FontWeight.SemiBold, MinWidth = 24, Height = 24,
            Padding = new Thickness(5, 1), CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => action();
        return button;
    }

    private void Refresh()
    {
        var loaded = _player.IsLoaded && _player.CurrentTrack != null;
        IsEnabled = loaded;
        Opacity = loaded ? 1 : 0.5;
        for (var i = 0; i < _hot.Length; i++) Show(_hot[i], CueKind.Hot, i);
        for (var i = 0; i < _saved.Length; i++) Show(_saved[i], CueKind.Loop, i);
        _jumpStep.Content = _player.BeatJumpBeats.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var looping = _player.ActiveLoop != null;
        _toggle.Content = looping ? L.T("Выход") : L.T("Петля");
        SetBackground(_toggle, looping ? CompactIcons.Hex(CuePoint.LoopColor) : null);
        SetBackground(_in, _player.LoopIn != null ? CompactIcons.Hex(CuePoint.LoopColor) : null);
    }

    /// <summary>Цвет пэда; null — обычный фон кнопки из темы (а не прозрачный).</summary>
    private static void SetBackground(Button button, IBrush? brush)
    {
        if (brush == null) button.ClearValue(BackgroundProperty);
        else button.Background = brush;
    }

    private void Show(Button button, CueKind kind, int slot)
    {
        var cue = _player.Cue(kind, slot);
        var label = kind == CueKind.Hot ? $"{slot + 1}" : $"L{slot + 1}";
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(cue?.Name) ? label : cue!.Name, FontSize = 11, FontWeight = FontWeight.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = cue == null ? CompactIcons.Secondary : Brushes.White,
        });
        if (cue != null)
            stack.Children.Add(new TextBlock
            {
                Text = MainWindow.Format(TimeSpan.FromSeconds(Math.Max(0, cue.Start))), FontSize = 9,
                HorizontalAlignment = HorizontalAlignment.Center, Foreground = Brushes.White, Opacity = 0.85,
            });
        button.Content = stack;
        SetBackground(button, cue == null ? null : CompactIcons.Hex(cue.DisplayColor));
        ToolTip.SetTip(button, (kind, cue) switch
        {
            (CueKind.Hot, null) => L.F("Поставить метку {0} здесь (клавиша {1})", slot + 1, slot + 1),
            (CueKind.Hot, _) => L.F("Перейти к метке {0} (клавиша {1}, Shift+{2} — удалить)", slot + 1, slot + 1, slot + 1),
            (_, null) => L.F("Сохранить текущую петлю в ячейку {0}", slot + 1),
            _ => L.F("Включить сохранённую петлю {0}", slot + 1),
        });
    }
}
