using Avalonia.Controls;
using Avalonia.Interactivity;
using Donskikh.Core.Mixing;

namespace Donskikh.App;

/// <summary>Кнопка AUTO в панели плеера и окно настроек автосведения (как <c>AutomixButton</c> на Mac).</summary>
public partial class MainWindow
{
    private void SetupAutomixUi()
    {
        if (_player == null) return;
        _player.MixChanged += UpdateAutomixButton;
        if (AutomixButton.ContextMenu is { } menu)
        {
            menu.Opening += (_, _) => BuildAutomixMenu(menu);
        }
        AutomixButton.MinWidth = AutomixButtonWidth();
        FadeButton.ContextMenu = CreateFadeMenu();
        UpdateAutomixButton();
    }

    /// <summary>Режимы сведения и «Настройки автосведения…» — одно меню для главного окна и среднего плеера.</summary>
    internal void BuildAutomixMenu(ContextMenu menu)
    {
        if (_player == null) return;
        menu.Items.Clear();
        foreach (var mode in AutomixModes.All)
        {
            var item = new MenuItem
            {
                Header = L.T(mode.Title()),
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = _player.Automix.IsEnabled && _player.Automix.Mode == mode,
            };
            item.Click += (_, _) => _player.Automix = _player.Automix with { Mode = mode, IsEnabled = true };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var settings = new MenuItem { Header = L.T("Настройки автосведения…") };
        settings.Click += (_, _) => OpenAutomixSettings();
        menu.Items.Add(settings);
    }

    /// <summary>Длина и вид фейда — правая кнопка на «Фейд» в главном окне и среднем плеере; то же — в настройках.</summary>
    internal void BuildFadeMenu(ContextMenu menu)
    {
        if (_player is not { } player) return;
        menu.Items.Clear();
        void Add(string title, string group, bool on, Action click)
        {
            var item = new MenuItem { Header = title, ToggleType = MenuItemToggleType.Radio, GroupName = group, IsChecked = on };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }
        foreach (var seconds in FadeCurves.SecondsOptions) Add(L.F("{0:0} с", seconds), "fade-seconds", player.FadeSeconds == seconds, () => player.FadeSeconds = seconds);
        menu.Items.Add(new Separator());
        foreach (var kind in FadeCurves.All) Add(kind.Title(), "fade-kind", player.FadeKind == kind, () => player.FadeKind = kind);
    }

    /// <summary>Меню кнопки «Фейд»: заполняется при открытии.</summary>
    internal ContextMenu CreateFadeMenu()
    {
        var menu = new ContextMenu();
        BuildFadeMenu(menu); // пустое меню не открывается
        menu.Opening += (_, _) => BuildFadeMenu(menu);
        return menu;
    }

    /// <summary>Ширина кнопки под самую длинную надпись («через 10 с», «100%») — кнопка не меняется во время сведения.</summary>
    private double AutomixButtonWidth()
    {
        double Measure(string text)
        {
            var block = new TextBlock { Text = text, FontSize = AutomixText.FontSize, FontWeight = AutomixText.FontWeight, FontFamily = AutomixText.FontFamily };
            block.Measure(Avalonia.Size.Infinity);
            return block.DesiredSize.Width;
        }
        return Math.Ceiling(new[] { "AUTO", "100%", L.F("через {0:0} с", 88) }.Max(Measure)) + 33; // поля капсулы 8 + 8, значок 11 и просвет 4
    }

    private void OnAutomixToggle(object? sender, RoutedEventArgs e) => ToggleAutomix();

    internal void ToggleAutomix()
    {
        if (_player == null) return;
        _player.Automix = _player.Automix with { IsEnabled = !_player.Automix.IsEnabled };
        UpdateAutomixButton();
    }

    /// <summary>Настройки автосведения — вкладка «Автосведение» окна «Настройки» (0.21.0).</summary>
    internal void OpenAutomixSettings() => OpenSettings(SettingsWindow.Tab.Automix);

    private void UpdateAutomixButton()
    {
        if (_player != null) ShowMixState(_player.MixState);
    }

    internal void ShowMixState(MixState state)
    {
        if (_player == null) return;
        var on = _player.Automix.IsEnabled;
        AutomixButton.IsChecked = on;
        AutomixText.Foreground = (Avalonia.Media.IBrush)this.FindResource(on ? "Accent" : "TextSecondary")!;
        AutomixText.Text = !on ? "AUTO" : state switch
        {
            MixState.Prepared p => L.F("через {0:0} с", Math.Round(p.SecondsLeft)),
            MixState.Mixing m => $"{Math.Round(m.Progress * 100):0}%",
            _ => "AUTO",
        };
        // Прогресс — масштабом, а не шириной: ширина полоски, посчитанная от ширины кнопки, в конце перехода растягивала кнопку.
        var progress = state is MixState.Mixing mix && on ? Math.Clamp(mix.Progress, 0, 1) : 0;
        AutomixProgress.IsVisible = progress > 0;
        AutomixProgress.RenderTransform = new Avalonia.Media.ScaleTransform(progress, 1);
        var mode = _player.Automix.Mode.Title();
        var tip = !on ? L.T("Автосведение выключено (Ctrl+Alt+A)") : state switch
        {
            MixState.Prepared p => L.F("{0} в «{1}» через {2:0} с", p.Mode.Title(), p.Next, Math.Round(p.SecondsLeft)),
            MixState.Mixing m => L.F("{0}: переход в «{1}»", m.Mode.Title(), m.Next),
            _ => L.F("Автосведение: {0} (Ctrl+Alt+A)", mode),
        };
        if (on && state is not MixState.Idle && _player.MixNote is { } note) tip += "\n" + note;
        ToolTip.SetTip(AutomixButton, tip);
    }
}
