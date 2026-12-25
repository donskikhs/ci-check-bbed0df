using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Donskikh.Audio;

namespace Donskikh.App;

/// <summary>
/// Эквалайзер — отдельное окно как на Mac (0.21.0): переключатель «Эквалайзер», пресеты группами («Свои настройки»,
/// «Встроенные», «Мои пресеты»), «Сохранить…», корзина, «поделиться» (импорт и экспорт), «Сбросить»; залитая АЧХ
/// с подписью; значение над каждой полосой; «Защита от перегрузки» и подсказка «Двойной щелчок по ползунку — 0 дБ»;
/// правый щелчок по полосе — «Сбросить полосу». ReplayGain — в «Настройки» → «Воспроизведение».
/// </summary>
public sealed class EqualizerWindow : Window
{
    private const string TrashIcon = "M9,3 H15 L16,5 H20 V7 H4 V5 H8 Z M6,8 H18 L17,21 H7 Z M9.5,10 V19 H11 V10 Z M13,10 V19 H14.5 V10 Z";
    private const string ShareIcon = "M12,2 L17,7 L15.6,8.4 L13,5.8 V15 H11 V5.8 L8.4,8.4 L7,7 Z M5,10 H9 V12 H7 V20 H17 V12 H15 V10 H19 V22 H5 Z";

    private readonly PlayerController _player;
    private readonly ToggleSwitch _enabled = new() { OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _preset = new() { MinWidth = 260, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _delete = IconButton(TrashIcon, L.T("Удалить пресет"));
    private readonly Slider _preamp = Vertical();
    private readonly TextBlock _preampValue = Value();
    private readonly CheckBox _protect = new() { Content = L.T("Защита от перегрузки") };
    private readonly Slider[] _bands = new Slider[30];
    private readonly TextBlock[] _bandValues = new TextBlock[30];
    private readonly EqResponseCurve _curve = new() { Height = 96 };
    private bool _updating;

    public EqualizerWindow(PlayerController player)
    {
        _player = player;
        Title = L.T("Эквалайзер");
        Width = 1020;
        Height = 500;
        MinWidth = 820;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Background") ?? Brushes.Black;
        // Полосы без заливки от низа (как на Mac): дорожка нейтральная, акцентом — только кружки.
        var track = new SolidColorBrush(Color.Parse("#3A3F44"));
        foreach (var key in new[] { "SliderTrackValueFill", "SliderTrackValueFillPointerOver", "SliderTrackValueFillPressed" })
            Resources[key] = track;
        // Кружок ползунка выходит за ширину ползунка (30): рамка проверки значения в шаблоне обрезала его наполовину.
        Styles.Add(new Style(x => x.OfType<Slider>().Template().OfType<DataValidationErrors>()) { Setters = { new Setter(ClipToBoundsProperty, false) } });

        // Полосы: значения сверху, ползунки, частоты снизу; предусиление отделено чертой (как на Mac).
        var bands = new Grid { ColumnDefinitions = new ColumnDefinitions("54,14," + string.Join(",", Enumerable.Repeat("*", 30))), Height = 250 };
        bands.RowDefinitions = new RowDefinitions("Auto,*,Auto");
        AddColumn(bands, 0, _preamp, _preampValue, L.T("Предусил."), null);
        var divider = new Border { Width = 1, Background = new SolidColorBrush(Color.Parse("#3A3F44")), HorizontalAlignment = HorizontalAlignment.Center };
        Grid.SetColumn(divider, 1);
        Grid.SetRowSpan(divider, 3);
        bands.Children.Add(divider);
        for (var i = 0; i < 30; i++)
        {
            _bands[i] = Vertical();
            _bandValues[i] = Value();
            var index = i;
            _bands[i].ValueChanged += (_, _) => { if (!_updating) BandChanged(index); };
            AddColumn(bands, i + 2, _bands[i], _bandValues[i], EqualizerDesign.Label(EqualizerDesign.Frequencies[i]), () => ResetBand(index));
        }
        _preamp.ValueChanged += (_, _) => { if (!_updating) Apply(_player.Equalizer with { Preamp = (float)_preamp.Value }); };
        _enabled.IsCheckedChanged += (_, _) => { if (!_updating) Apply(_player.Equalizer with { IsEnabled = _enabled.IsChecked == true }); };
        _protect.IsCheckedChanged += (_, _) => { if (!_updating) Apply(_player.Equalizer with { PreventsClipping = _protect.IsChecked == true }); };
        _preset.SelectionChanged += (_, _) => { if (!_updating) PresetChosen(); };

        var save = new Button { Content = L.T("Сохранить…"), VerticalAlignment = VerticalAlignment.Center };
        save.Click += async (_, _) =>
        {
            var name = await InputWindow.Ask(this, L.T("Пресет эквалайзера"), L.T("Название пресета:"), "", L.T("Сохранить"));
            if (string.IsNullOrWhiteSpace(name)) return;
            _player.SaveUserPreset(name.Trim());
            Refresh();
        };
        _delete.Click += async (_, _) => await DeletePresetAsync();
        var share = IconButton(ShareIcon, L.T("Импорт и экспорт пресетов"));
        var import = new MenuItem { Header = L.T("Импортировать пресеты…") };
        import.Click += async (_, _) => await ImportPresetsAsync();
        var export = new MenuItem { Header = L.T("Экспортировать мои пресеты…") };
        export.Click += async (_, _) => await ExportPresetsAsync();
        share.Flyout = new MenuFlyout { Items = { import, export } };
        var reset = new Button { Content = L.T("Сбросить"), VerticalAlignment = VerticalAlignment.Center };
        reset.Click += (_, _) => Reset();

        var top = new DockPanel { LastChildFill = false };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { new TextBlock { Text = L.T("Эквалайзер"), FontSize = 15, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center }, _enabled } };
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { new TextBlock { Text = L.T("Пресет"), VerticalAlignment = VerticalAlignment.Center }, _preset, save, _delete, share, reset },
        };
        DockPanel.SetDock(left, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        top.Children.Add(left);
        top.Children.Add(right);

        var hint = new TextBlock { Text = L.T("Двойной щелчок по ползунку — 0 дБ"), FontSize = 12, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center };
        var bottom = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(_protect, Dock.Left);
        DockPanel.SetDock(hint, Dock.Right);
        bottom.Children.Add(_protect);
        bottom.Children.Add(hint);
        ToolTip.SetTip(_protect, L.T("Общий уровень снижается на высоту пика АЧХ: подъём полос не даёт перегрузки."));

        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(18), Spacing = 14,
                Children =
                {
                    top,
                    new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = _curve },
                    bands,
                    bottom,
                },
            },
        };
        // Пресет поменяли в среднем плеере — окно показывает то же, когда снова становится активным.
        Activated += (_, _) => Refresh();
        Refresh();
    }

    /// <summary>Ползунки полос (предусиление первым) — для проверок.</summary>
    internal IReadOnlyList<Slider> Sliders => [_preamp, .. _bands];
    internal TextBlock[] BandValues => _bandValues;
    internal ComboBox PresetBox => _preset;
    internal ToggleSwitch EnabledSwitch => _enabled;
    internal EqResponseCurve Curve => _curve;

    private static Button IconButton(string geometry, string tip)
    {
        var button = new Button
        {
            Content = new PathIcon { Data = StreamGeometry.Parse(geometry), Width = 16, Height = 16 },
            Padding = new Thickness(10, 7), VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(button, tip);
        return button;
    }

    private static Slider Vertical() => new()
    {
        Orientation = Orientation.Vertical, Minimum = -12, Maximum = 12, TickFrequency = 0.1, IsSnapToTickEnabled = true,
        Width = 30, ClipToBounds = false, // иначе кружок ползунка обрезан наполовину (снимок обхода окон)
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    private static TextBlock Value() => new() { FontSize = 11, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) };

    private void AddColumn(Grid grid, int column, Slider slider, TextBlock value, string label, Action? reset)
    {
        Grid.SetColumn(value, column);
        Grid.SetColumn(slider, column);
        Grid.SetRow(slider, 1);
        var text = new TextBlock { Text = label, FontSize = 10, Foreground = Brushes.Gray, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
        Grid.SetColumn(text, column);
        Grid.SetRow(text, 2);
        // Двойной щелчок по ползунку — 0 дБ (как на Mac).
        slider.DoubleTapped += (_, e) => { slider.Value = 0; e.Handled = true; };
        if (reset != null)
        {
            var item = new MenuItem { Header = L.T("Сбросить полосу") };
            item.Click += (_, _) => reset();
            slider.ContextMenu = new ContextMenu { Items = { item } };
        }
        grid.Children.Add(value);
        grid.Children.Add(slider);
        grid.Children.Add(text);
    }

    internal void ResetBand(int index) => _bands[index].Value = 0;

    private void BandChanged(int index)
    {
        var gains = (float[])_player.Equalizer.Gains.Clone();
        gains[index] = (float)Math.Round(_bands[index].Value, 1);
        Apply(_player.Equalizer with { Gains = gains, PresetId = null, IsEnabled = true });
    }

    /// <summary>Пункт списка пресетов: заголовок группы (не выбирается) или пресет (null — «Свои настройки»).</summary>
    private sealed record PresetEntry(EqualizerPreset? Preset);

    private void PresetChosen()
    {
        if (_preset.SelectedItem is not ComboBoxItem { Tag: PresetEntry entry }) return;
        if (entry.Preset is not { } p) { Apply(_player.Equalizer with { PresetId = null }); return; }
        Apply(_player.Equalizer with { Gains = (float[])p.Gains.Clone(), Preamp = p.Preamp, PresetId = p.Id, IsEnabled = true });
    }

    /// <summary>Выбрать пресет по id (как выбор в списке).</summary>
    internal void SelectPreset(string id)
    {
        var item = _preset.Items.OfType<ComboBoxItem>().First(i => i.Tag is PresetEntry { Preset: { } p } && p.Id == id);
        _preset.SelectedItem = item;
    }

    internal void Reset() => Apply(_player.Equalizer with { Gains = new float[30], Preamp = 0, PresetId = "flat" });

    private async Task DeletePresetAsync()
    {
        if (_player.Presets.FirstOrDefault(p => p.Id == _player.Equalizer.PresetId) is not { IsBuiltIn: false } p) return;
        if (!await MessageWindow.Show(this, L.T("Удалить пресет"), L.F("Удалить пресет «{0}»?", p.Name), primary: L.T("Удалить"), secondary: L.T("Отмена"))) return;
        _player.DeleteUserPreset(p.Id);
        Apply(_player.Equalizer with { PresetId = null });
    }

    private void Apply(EqualizerSettings settings)
    {
        _updating = true;
        try { _player.Equalizer = settings; }
        finally { _updating = false; }
        Refresh();
    }

    private void Refresh()
    {
        _updating = true;
        try
        {
            var s = _player.Equalizer;
            _enabled.IsChecked = s.IsEnabled;
            _protect.IsChecked = s.PreventsClipping;
            _preamp.Value = s.Preamp;
            _preampValue.Text = Db(s.Preamp);
            for (var i = 0; i < 30; i++)
            {
                _bands[i].Value = s.Gains[i];
                _bandValues[i].Text = Db(s.Gains[i]);
            }
            FillPresets(s);
            var current = _player.Presets.FirstOrDefault(p => p.Id == s.PresetId);
            _delete.IsEnabled = current is { IsBuiltIn: false };
            var filterGains = s.FilterGains();
            _curve.Points = EqualizerDesign.Curve(filterGains, 200);
            _curve.Offset = s.EffectiveGlobalGain(filterGains);
            _curve.IsOn = s.IsEnabled;
            _curve.Accent = Application.Current?.FindResource("Accent") as ISolidColorBrush ?? Brushes.YellowGreen;
            _curve.InvalidateVisual();
        }
        finally { _updating = false; }
    }

    private void FillPresets(EqualizerSettings s)
    {
        var items = new List<ComboBoxItem>();
        ComboBoxItem Header(string text) => new() { Content = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brushes.Gray }, IsEnabled = false };
        ComboBoxItem Entry(string title, EqualizerPreset? p) => new() { Content = title, Tag = new PresetEntry(p), Padding = new Thickness(20, 6, 12, 6) };
        items.Add(Header(L.T("Свои настройки")));
        var custom = Entry(L.T("Свои настройки"), null);
        items.Add(custom);
        items.Add(Header(L.T("Встроенные")));
        foreach (var p in _player.Presets.Where(p => p.IsBuiltIn)) items.Add(Entry(L.T(p.Name), p));
        var mine = _player.Presets.Where(p => !p.IsBuiltIn).ToList();
        if (mine.Count > 0)
        {
            items.Add(Header(L.T("Мои пресеты")));
            foreach (var p in mine) items.Add(Entry(p.Name, p));
        }
        _preset.ItemsSource = items;
        _preset.SelectedItem = items.FirstOrDefault(i => i.Tag is PresetEntry { Preset: { } p } && p.Id == s.PresetId) ?? custom;
    }

    internal static string Db(float v) => Math.Abs(v) < 0.05 ? "0" : v.ToString("+0.0;-0.0", System.Globalization.CultureInfo.InvariantCulture);

    private static readonly FilePickerFileType PresetFileType = new(L.T("Пресеты эквалайзера")) { Patterns = ["*.json"] };

    private async Task ImportPresetsAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Импортировать пресеты…"), AllowMultiple = false, FileTypeFilter = [PresetFileType],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        try
        {
            var count = _player.ImportPresets(await File.ReadAllBytesAsync(path));
            Refresh();
            await MessageWindow.Show(this, L.T("Пресеты эквалайзера"), L.F("Добавлено пресетов: {0}", count));
        }
        catch (Exception ex) when (ex is EqualizerPresetFile.ImportException or IOException or UnauthorizedAccessException)
        {
            await MessageWindow.Show(this, L.T("Пресеты не добавлены"), ex.Message);
        }
    }

    private async Task ExportPresetsAsync()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("Экспортировать мои пресеты…"), SuggestedFileName = "DONSKIKH-EQ.json", DefaultExtension = "json",
            FileTypeChoices = [PresetFileType],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try { await File.WriteAllTextAsync(path, _player.ExportPresets(L.T("Мой пресет")), new System.Text.UTF8Encoding(false)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await MessageWindow.Show(this, L.T("Пресеты не сохранены"), ex.Message);
        }
    }
}

/// <summary>
/// АЧХ эквалайзера (с общим уровнем), как на Mac: линия по логарифмической шкале 20 Гц – 20 кГц, ±12 дБ, область
/// между кривой и 0 дБ залита акцентом 15 %, в углу подпись «АЧХ» / «Эквалайзер выключен». Годится и для компактной
/// панели эквалайзера.
/// </summary>
public sealed class EqResponseCurve : Control
{
    private static readonly double[] GridFrequencies = [31, 63, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

    public (double Frequency, double Gain)[] Points { get; set; } = [];
    public double Offset { get; set; }
    public bool IsOn { get; set; }
    public ISolidColorBrush Accent { get; set; } = Brushes.YellowGreen;

    /// <summary>Подпись в углу.</summary>
    public string Caption => IsOn ? L.T("АЧХ") : L.T("Эквалайзер выключен");

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        context.FillRectangle(new SolidColorBrush(Color.Parse("#1E2023")), new Rect(Bounds.Size));
        double lo = Math.Log10(20), hi = Math.Log10(20000);
        double X(double f) => (Math.Log10(f) - lo) / (hi - lo) * w;
        double Y(double db) => h / 2 - Math.Clamp(db, -12, 12) / 12 * (h / 2 - 6);
        var grid = new Pen(new SolidColorBrush(Color.Parse("#2C3034")), 1);
        foreach (var f in GridFrequencies) context.DrawLine(grid, new Point(X(f), 0), new Point(X(f), h));
        context.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#3A3F44")), 1), new Point(0, Y(0)), new Point(w, Y(0)));
        var color = IsOn ? Accent.Color : Colors.Gray;
        if (Points.Length >= 2)
        {
            var points = Points.Select(p => new Point(X(p.Frequency), Y(p.Gain + Offset))).ToList();
            var fill = new StreamGeometry();
            using (var g = fill.Open())
            {
                g.BeginFigure(new Point(points[0].X, Y(0)), true);
                foreach (var p in points) g.LineTo(p);
                g.LineTo(new Point(points[^1].X, Y(0)));
                g.EndFigure(true);
            }
            context.DrawGeometry(new SolidColorBrush(color, 0.15), null, fill);
            var line = new StreamGeometry();
            using (var g = line.Open())
            {
                g.BeginFigure(points[0], false);
                foreach (var p in points.Skip(1)) g.LineTo(p);
                g.EndFigure(false);
            }
            context.DrawGeometry(null, new Pen(new SolidColorBrush(color), 2), line);
        }
        var text = new FormattedText(Caption, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            Typeface.Default, 11, Brushes.Gray);
        context.DrawText(text, new Point(10, 6));
    }
}

