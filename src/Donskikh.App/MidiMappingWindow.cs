using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core.DJ;

namespace Donskikh.App;

/// <summary>
/// «Свои назначения MIDI» (Mac 1.1.13, «Настройки → Контроллер → Свои назначения»): кнопки, пэды и ручки любого
/// MIDI-контроллера на 35 действий плеера; у XP2 — поверх готовой раскладки. «Назначить» — нажмите кнопку или
/// поверните ручку на контроллере.
/// </summary>
public sealed class MidiMappingWindow : Window
{
    private readonly MainWindow _main;
    private readonly StackPanel _rows = new() { Spacing = 2 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly TextBlock _last = new() { FontSize = 12 };

    public MidiMappingWindow(MainWindow main)
    {
        _main = main;
        Title = L.T("Свои назначения MIDI");
        Width = 620;
        Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        var secondary = (IBrush?)Application.Current?.FindResource("TextSecondary") ?? Brushes.Gray;
        _status.Foreground = _last.Foreground = secondary;
        var reset = new Button { Content = L.T("Сбросить все") };
        reset.Click += (_, _) => { _main.MidiMapping.Bindings.Clear(); _main.SaveMidiMapping(); Fill(); };
        var close = new Button { Content = L.T("Готово"), IsDefault = true };
        close.Click += (_, _) => Close();
        var root = new DockPanel { Margin = new Thickness(18) };
        var header = new StackPanel
        {
            Spacing = 6, Margin = new Thickness(0, 0, 0, 12),
            Children =
            {
                new TextBlock { Text = L.T("Кнопки, пэды и ручки любого MIDI-контроллера. У Pioneer DDJ-XP2 своё назначение — поверх готовой раскладки."), TextWrapping = TextWrapping.Wrap },
                _status, _last,
            },
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), Children = { reset, close } };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(buttons);
        root.Children.Add(new ScrollViewer { Content = _rows });
        Content = root;
        _main.MidiControlTouched += OnTouched;
        Closed += (_, _) => { _main.MidiControlTouched -= OnTouched; _main.MidiLearnTarget = null; };
        Fill();
    }

    private bool _learning;

    /// <summary>
    /// Тронули элемент контроллера. Ручка шлёт десятки сообщений в секунду: список перестраивается только когда
    /// назначение состоялось, подсказка — не чаще 5 раз в секунду (как на Mac).
    /// </summary>
    private void OnTouched(string text)
    {
        var now = DateTime.UtcNow;
        if (text != _lastText || now - _lastShown >= TimeSpan.FromSeconds(0.2))
        {
            _last.Text = L.T("Последний элемент:") + " " + text;
            _lastText = text;
            _lastShown = now;
        }
        if (_learning && _main.MidiLearnTarget == null) { _learning = false; Fill(); }
    }

    private string? _lastText;
    private DateTime _lastShown;

    internal void Fill()
    {
        _rows.Children.Clear();
        var inputs = _main.Controller?.Inputs ?? [];
        _status.Text = _main.MidiLearnTarget is { } t ? L.F("Нажмите кнопку или поверните ручку для «{0}»…", ActionTitle(t))
            : inputs.Count == 0 ? L.T("MIDI-контроллер не подключён.") : L.T("Подключено:") + " " + string.Join(", ", inputs);
        string? group = null;
        foreach (var action in Enum.GetValues<AssignableAction>())
        {
            if (action.Group() != group)
            {
                group = action.Group();
                _rows.Children.Add(new TextBlock { Text = L.T(group), FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
            }
            var bound = _main.MidiMapping.Bindings.TryGetValue(action, out var b) ? b : null;
            var label = bound == null ? L.T("не назначено") : $"{(bound.Device.Length > 0 ? bound.Device + ": " : "")}{L.F(bound.Title.Key, bound.Title.Number, bound.Title.Channel)}";
            var learn = new Button { Content = _main.MidiLearnTarget == action ? L.T("Ждём…") : L.T("Назначить"), Padding = new Thickness(8, 2) };
            learn.Click += (_, _) => { _main.MidiLearnTarget = _main.MidiLearnTarget == action ? null : action; _learning = _main.MidiLearnTarget != null; Fill(); };
            var clear = new Button { Content = "×", Padding = new Thickness(8, 2), IsEnabled = bound != null };
            ToolTip.SetTip(clear, L.T("Снять назначение"));
            clear.Click += (_, _) => { _main.MidiMapping.Bindings.Remove(action); _main.SaveMidiMapping(); Fill(); };
            var row = new DockPanel { Margin = new Thickness(0, 1) };
            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { learn, clear } };
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(right);
            row.Children.Add(new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = ActionTitle(action) },
                    new TextBlock { Text = label, FontSize = 11, Foreground = _status.Foreground },
                },
            });
            _rows.Children.Add(row);
        }
    }

    private static string ActionTitle(AssignableAction a) => a.Title() is var (key, n) && n is { } number ? L.F(key, number) : L.T(a.Title().Key);
}
