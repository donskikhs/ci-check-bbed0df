using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Горячие клавиши — как настройки «Горячие клавиши» на Mac: глобальные сочетания по группам (работают, когда
/// плеер в фоне), запись нового сочетания, медиаклавиши и системная панель Windows; в конце — справочная таблица
/// «Сочетания в окне плеера». Вкладка «Клавиши» окна «Настройки» (0.21.0; раньше — окно «Горячие клавиши»).
/// </summary>
public sealed class HotkeysSettingsPanel : UserControl
{
    private readonly MainWindow _owner;
    private readonly StackPanel _list = new() { Spacing = 4 };
    private readonly CheckBox _global = new() { Content = L.T("Глобальные сочетания (работают, когда плеер в фоне)") };
    private readonly CheckBox _media = new() { Content = L.T("Медиаклавиши клавиатуры и наушников, панель Windows «Сейчас играет»") };
    private readonly TextBlock _note = new() { FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };
    private HotkeyAction? _recording;
    private bool _updating;

    public HotkeysSettingsPanel(MainWindow owner)
    {
        _owner = owner;
        Focusable = true;
        _global.IsCheckedChanged += (_, _) => { if (!_updating) Save(Settings with { GlobalEnabled = _global.IsChecked == true }); };
        _media.IsCheckedChanged += (_, _) => { if (!_updating) Save(Settings with { MediaKeysEnabled = _media.IsChecked == true }); };
        var defaults = new Button { Content = L.T("По умолчанию") };
        defaults.Click += (_, _) => Save(Settings with { Bindings = HotkeySettings.DefaultBindings });
        Content = new StackPanel
        {
            Spacing = 10,
            Children = { _global, _media, _list, _note, defaults, ReferenceTable() },
        };
        // Клавиши ловятся до кнопок (иначе Пробел и Enter нажали бы кнопку записи, а не стали сочетанием).
        AddHandler(KeyDownEvent, OnKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Refresh();
    }

    private HotkeySettings Settings => _owner.Hotkeys;

    /// <summary>Идёт запись сочетания (для проверок).</summary>
    internal bool IsRecording => _recording != null;

    /// <summary>Ушли из окна или со вкладки — запись сочетания прекращается (иначе следующая клавиша ушла бы сюда).</summary>
    public void CancelRecording()
    {
        if (_recording == null) return;
        _recording = null;
        Refresh();
    }

    /// <summary>Сочетания в главном окне (как справочная таблица на Mac): что работает, когда плеер на экране.</summary>
    internal static readonly (string Keys, string Action)[] WindowShortcuts =
    [
        ("Пробел", "Играть / пауза"),
        ("Enter", "Играть выбранный трек"),
        ("Ctrl+→ / Ctrl+←", "Следующий / предыдущий трек"),
        ("Ctrl+Alt+A", "Автосведение вкл/выкл"),
        ("Ctrl+F", "Поиск"),
        ("Ctrl+,", "Настройки"),
        ("F1", "Справка"),
        ("Ctrl+C / Ctrl+X / Ctrl+V", "Копировать, вырезать, вставить треки"),
        ("Delete", "Убрать выбранное"),
        ("1–8", "Метки 1–8: поставить или перейти (панель меток открыта)"),
        ("Shift+1–8", "Удалить метку"),
        ("I / O", "Начало / конец петли"),
        ("L", "Петля вкл/выкл"),
        ("[ / ]", "Beat Jump назад / вперёд"),
        ("− / =", "Половина / двойная длина петли"),
    ];

    private static Control ReferenceTable()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,16,*"), Margin = new Thickness(0, 4, 0, 0) };
        var row = 0;
        foreach (var (keys, action) in WindowShortcuts)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var k = new TextBlock { Text = L.T(keys), FontFamily = new FontFamily("Consolas,Menlo,monospace"), Margin = new Thickness(0, 3) };
            var a = new TextBlock { Text = L.T(action), Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3) };
            Grid.SetRow(k, row); Grid.SetRow(a, row); Grid.SetColumn(a, 2);
            grid.Children.Add(k); grid.Children.Add(a);
            row++;
        }
        return new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = L.T("Сочетания в окне плеера"), FontSize = 13, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 14, 0, 0) },
                grid,
            },
        };
    }

    private void Save(HotkeySettings settings)
    {
        _owner.SaveHotkeys(settings);
        Refresh();
    }

    private void Refresh()
    {
        _updating = true;
        _global.IsChecked = Settings.GlobalEnabled;
        _media.IsChecked = Settings.MediaKeysEnabled;
        _updating = false;
        _list.Children.Clear();
        foreach (var group in HotkeyActions.All.GroupBy(a => a.Group()))
        {
            _list.Children.Add(new TextBlock { Text = L.T(group.Key), FontSize = 13, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 2) });
            foreach (var action in group)
            {
                var combo = Settings.Bindings.TryGetValue(action, out var c) ? c.ToString() : "—";
                var change = new Button { Content = _recording == action ? L.T("Нажмите клавишу или сочетание…") : combo, MinWidth = 170, HorizontalContentAlignment = HorizontalAlignment.Center };
                change.Click += (_, _) => { _recording = action; Refresh(); Focus(); };
                var clear = new Button { Content = "✕", IsEnabled = Settings.Bindings.ContainsKey(action) };
                ToolTip.SetTip(clear, L.T("Убрать сочетание"));
                clear.Click += (_, _) => Save(Settings.Assign(null, action).Settings);
                var row = new DockPanel { LastChildFill = true };
                DockPanel.SetDock(clear, Dock.Right);
                DockPanel.SetDock(change, Dock.Right);
                row.Children.Add(clear);
                row.Children.Add(change);
                row.Children.Add(new TextBlock { Text = L.T(action.Title()), VerticalAlignment = VerticalAlignment.Center });
                _list.Children.Add(row);
            }
        }
        var failed = OperatingSystem.IsWindows() ? "" : L.T("Глобальные сочетания и панель медиа работают в Windows.");
        _note.Text = L.T("С Ctrl, Win и клавиши F1–F24 работают, даже когда плеер в фоне. Одна клавиша (или с Shift, Alt) — только в окне плеера, чтобы не мешать набору текста.") + (failed.Length > 0 ? "\n" + failed : "");
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_recording is not { } action) return;
        e.Handled = true;
        if (e.Key == Key.Escape) { _recording = null; Refresh(); return; }
        if (MainWindow.ComboOf(e) is not { } combo) return; // пока зажаты только Ctrl, Shift…
        if (combo.IsValidGlobal ? GlobalHotkeys.VirtualKey(combo.Key) == null : !combo.IsValidInWindow)
        {
            _note.Text = L.T("Эта клавиша нужна самому плееру или Windows — выберите другую.");
            return;
        }
        _recording = null;
        var (settings, previous) = Settings.Assign(combo, action);
        Save(settings);
        if (previous is { } p) _note.Text = L.F("Сочетание снято с «{0}».", L.T(p.Title()));
    }
}
