using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Donskikh.Core.DJ;
using Donskikh.Core.Player;

namespace Donskikh.App;

public enum CompactMode { Medium, Mini }

/// <summary>
/// Средний и мини-плеер (как <c>CompactPlayers.swift</c> на Mac).
/// Мини — полоска 420×72 без рамки в правом верхнем углу: обложка, название, «назад / играть / вперёд», булавка
/// и «развернуть», волна с метками и временами.
/// Средний — окно без заголовка: строка значков (булавка, эквалайзер, «что показывать», обложка, мини, полный),
/// обложка 150, название, исполнитель, альбом, капсулы BPM / тональность / формат, волна с метками, пэды меток,
/// кнопки, громкость, AUTO и панель списка (<see cref="CompactPlaylistPanel"/>).
/// Перетаскивается за фон; правая кнопка — режимы, «поверх всех окон», выход.
/// Закрыть окно (крестик, Alt+F4) — закрыть программу: режим запомнится и откроется при следующем запуске.
/// </summary>
public sealed class CompactPlayerWindow : Window
{
    private readonly MainWindow _main;
    private readonly PlayerController _player;
    private readonly CompactMode _mode;
    private readonly Image _art = new() { Stretch = Stretch.UniformToFill };
    private readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _artist = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _album = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _badges = new() { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _elapsed = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
    private readonly TextBlock _remaining = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly CompactWaveView _wave = new();
    private readonly PathIcon _playIcon = new() { Width = 18, Height = 18 };
    private readonly ToggleButton _shuffle = new();
    private readonly ToggleButton _fade = new();
    private readonly ToggleButton _stopAfter = new();
    private readonly ToggleButton _repeat = new();
    private readonly PathIcon _repeatIcon = new() { Width = 16, Height = 16 };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 1, MinWidth = 100 };
    private readonly ToggleButton _auto = new();
    private Button? _pin, _eqButton, _sections, _artButton;
    private Border? _artBox;
    private CompactCuePads? _pads;
    private CompactPlaylistPanel? _panel;
    private double _cuesDuration = -1;
    private Point _waveMenuPoint;
    private bool _updating;
    private long? _trackShown = -1;

    /// <summary>Закрыто кнопкой «Полный плеер» (или из кода) — показать главное окно.</summary>
    public bool ReturnToFull { get; internal set; } = true;

    public CompactPlayerWindow(MainWindow main, PlayerController player, CompactMode mode)
    {
        _main = main;
        _player = player;
        _mode = mode;
        Title = mode == CompactMode.Mini ? L.T("DONSKIKH — мини-плеер") : L.T("DONSKIKH — средний плеер");
        Background = CompactIcons.Res("Surface") as IBrush ?? Brushes.Black;
        if (mode == CompactMode.Mini)
        {
            // Mac: 420×72, без заголовка и рамки, поверх всех окон, в правом верхнем углу.
            WindowDecorations = WindowDecorations.None;
            CanResize = false;
            Width = 420;
            Height = 72;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }
        else
        {
            // Mac: окно без заголовка 380×800; значки — на линии, где были бы кнопки окна.
            WindowDecorations = WindowDecorations.BorderOnly;
            // Windows рисует над окном с рамкой, но без заголовка полосу в 7 точек, белую (отчёт 6fa090; видно и на Server 2022,
            // и на 2025): окно занимает и её место. Размер окна и растягивание за края от этого не меняются.
            if (OperatingSystem.IsWindows()) ExtendClientAreaToDecorationsHint = true;
            CanResize = true;
            Width = 380;
            Height = 800;
            MinWidth = 340;
            MinHeight = 640;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        Topmost = mode == CompactMode.Mini ? main.CompactPrefs.MiniOnTop : main.CompactPrefs.MediumOnTop;
        _artist.Foreground = _elapsed.Foreground = _remaining.Foreground = CompactIcons.Secondary;
        _album.Foreground = new SolidColorBrush(Colors.White, 0.38);
        _wave.PlayedBrush = CompactIcons.Accent;
        _wave.SeekRequested += p => _player.Seek(p);
        _volume.ValueChanged += (_, e) => { if (!_updating) _player.Volume = (float)e.NewValue; };

        Content = mode == CompactMode.Mini ? BuildMini() : BuildMedium();
        ContextMenu = BuildMenu();
        ApplyPrefs(main.CompactPrefs, save: false);
        _wave.ContextMenu = new ContextMenu();
        _wave.ContextMenu.Opening += (_, _) => BuildWaveMenu(_wave.ContextMenu);
        _wave.PointerPressed += (_, e) => { if (e.GetCurrentPoint(_wave).Properties.IsRightButtonPressed) _waveMenuPoint = e.GetPosition(_wave); };

        // Щелчок по плееру закрывает открытое меню правой кнопки. Без этого он сразу начинал перенос окна, а меню
        // оставалось висеть (отчёт 6ec836): Windows ведёт перенос сама, пока кнопку не отпустят.
        AddHandler(PointerPressedEvent, (_, _) => _pressClosedMenu = CloseOpenMenus(), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerPressed += (_, e) =>
        {
            if (!_pressClosedMenu && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && !IsInteractive(e.Source))
                BeginMoveDrag(e);
        };
        AddHandler(KeyDownEvent, OnKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _main.TrackHeldKeys(this);
        Closing += (_, e) =>
        {
            // Крестик, Alt+F4, «Закрыть окно» на панели задач — выход из программы (окно программы одно).
            if (e.IsProgrammatic || _main.IsShuttingDown) return;
            e.Cancel = true;
            _ = _main.QuitFromCompactAsync();
        };
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.Handled = true;
            // Свои строки, отпущенные мимо списка: в переносе есть и файлы (для Проводника), но сам плеер их не принимает.
            e.DragEffects = e.DataTransfer.Contains(MainWindow.TracksFormat) ? DragDropEffects.None
                : e.DataTransfer.Contains(DataFormat.File) || e.DataTransfer.Contains(DataFormat.Text) ? DragDropEffects.Copy : DragDropEffects.None;
        });
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            e.Handled = true;
            if (e.DataTransfer.Contains(MainWindow.TracksFormat)) return;
            _ = AcceptDropAsync(MainWindow.DroppedPaths(e), _panel?.TakeFilePlace());
        });
        Opened += (_, _) => PlaceOnScreen();
        PositionChanged += (_, _) => PlaceMoved();
        SizeChanged += (_, _) => PlaceMoved();
        _placeTimer.Tick += (_, _) => SavePlace();
        Closing += (_, _) => { if (_placeTimer.IsEnabled) SavePlace(); };
        _player.Changed += Refresh;
        _player.DevicesChanged += OnDevicesChanged;
        _player.CuesChanged += RefreshCues;
        _player.WaveformChanged += OnWaveform;
        Closed += (_, _) =>
        {
            _player.Changed -= Refresh;
            _player.DevicesChanged -= OnDevicesChanged;
            _player.CuesChanged -= RefreshCues;
            _player.WaveformChanged -= OnWaveform;
            _pads?.Detach();
            _placeTimer.Stop();
        };
        _art.Source = main.CurrentArtwork;
        Refresh();
    }

    // ── Для тестов ────────────────────────────────────────────────────────────

    internal CompactMode Mode => _mode;
    internal CompactPlaylistPanel? Panel => _panel;
    internal CompactCuePads? Pads => _pads;
    internal ToggleButton AutoButton => _auto;
    internal ToggleButton StopAfterButton => _stopAfter;
    internal CompactWaveView Wave => _wave;
    internal Border? ArtBox => _artBox;
    internal string ElapsedText => _elapsed.Text ?? "";
    internal string RemainingText => _remaining.Text ?? "";
    internal IEnumerable<string> BadgeTexts => _badges.Children.OfType<Border>().Select(b => b.Child).OfType<TextBlock>().Select(t => t.Text ?? "");

    /// <summary>Переключить блок «что показывать» (как пункт меню).</summary>
    internal void ToggleSection(string section) =>
        ApplyPrefs(_main.CompactPrefs.With(section, !_main.CompactPrefs.Has(section)));

    internal void ToggleArtwork() => ApplyPrefs(_main.CompactPrefs with { HideArtwork = !_main.CompactPrefs.HideArtwork });

    internal void TogglePin() => ApplyPrefs(_mode == CompactMode.Mini
        ? _main.CompactPrefs with { MiniOnTop = !Topmost }
        : _main.CompactPrefs with { MediumOnTop = !Topmost });

    /// <summary>
    /// Файлы и папки из Проводника (отчёт 10b08d, 16.12): всегда в медиатеку; открыта очередь или обычный плейлист — ещё и туда.
    /// В мини-плеере списка нет — в очередь.
    /// </summary>
    internal async Task AcceptDropAsync(IReadOnlyList<string> paths, CompactPlaylistPanel.FilePlace? at = null)
    {
        var target = _panel?.Current ?? PanelSource.Queue;
        var message = await _main.AcceptCompactDropAsync(paths, target, at);
        _panel?.ShowNote(message);
        _panel?.Refresh();
    }

    // ── Сборка ────────────────────────────────────────────────────────────────

    private void OnWaveform(float[]? levels) => _wave.Levels = levels;

    private static PathIcon MakeIcon(string key, double size = 18) =>
        new() { Data = CompactIcons.Res(key) as Geometry, Width = size, Height = size };

    private Button Transport(string icon, Action action, string tip, bool accent = false)
    {
        var b = new Button { Content = accent ? _playIcon : MakeIcon(icon) };
        b.Classes.Add("transport");
        if (accent)
        {
            // «Играть» — крупный лаймовый круг, как на Mac.
            b.Classes.Add("accent");
            b.Width = b.Height = _mode == CompactMode.Mini ? 34 : 44;
            b.CornerRadius = new CornerRadius(22);
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.VerticalContentAlignment = VerticalAlignment.Center;
            b.Padding = new Thickness(0);
        }
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => action();
        return b;
    }

    private readonly List<Border> _artFrames = [];

    /// <summary>
    /// Нота на заглушке — рисунок в своих координатах (холст 16,5×19 вокруг ноты), вписанный в квадрат по центру.
    /// Растяжение фигуры по её границам (Stretch) сдвигало ноту вправо вниз — на Windows и в снимках обхода.
    /// </summary>
    private static Control NoteIcon(double size) => new Viewbox
    {
        Width = size, Height = size, Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Child = new Canvas
        {
            Width = 16.5, Height = 19,
            Children = { new Avalonia.Controls.Shapes.Path { Data = CompactIcons.Res("IconNote") as Geometry, Fill = ArtworkPlaceholder.NoteBrush } },
        },
    };

    private Border Art(double size, double radius)
    {
        var inner = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(radius), ClipToBounds = true,
            Background = ArtworkPlaceholder.Brush(Donskikh.Core.Library.ArtworkSeed.For(_player.CurrentTrack)),
            Child = new Panel { Children = { NoteIcon(size * 0.3), _art } },
        };
        _artFrames.Add(inner);
        // Тень — отдельной подложкой под обложкой: тень на родителе обрезающей рамки сдвигала ноту вправо вниз
        // (ошибка отрисовки Avalonia; видно на Windows и в снимках обхода, 09.12).
        var host = new Border { Child = new Panel(), HorizontalAlignment = HorizontalAlignment.Center };
        if (size > 100)
            ((Panel)host.Child).Children.Add(new Border
            {
                Width = size, Height = size, CornerRadius = new CornerRadius(radius), Background = Brushes.Black,
                BoxShadow = BoxShadows.Parse("0 4 10 0 #40000000"),
            });
        ((Panel)host.Child).Children.Add(inner);
        return host;
    }

    private Grid WaveRow(double height, double timeWidth)
    {
        _wave.Height = height;
        _wave.FlagHeight = height >= 30 ? 11 : 8;
        _elapsed.Width = _remaining.Width = timeWidth;
        _elapsed.Margin = new Thickness(0, 0, 6, 0);
        _remaining.Margin = new Thickness(6, 0, 0, 0);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(_wave, 1);
        Grid.SetColumn(_remaining, 2);
        grid.Children.Add(_elapsed);
        grid.Children.Add(_wave);
        grid.Children.Add(_remaining);
        return grid;
    }

    private Control BuildMini()
    {
        var transport = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                Transport("IconPrevious", _player.Previous, L.T("Предыдущий")),
                Transport("IconPlay", _player.TogglePlayPause, L.T("Играть / пауза"), accent: true),
                Transport("IconNext", _player.Next, L.T("Следующий")),
            },
        };
        _pin = CompactIcons.Button(CompactIcons.Pin, "", TogglePin, 13);
        var expand = CompactIcons.Button(CompactIcons.Expand, L.T("Развернуть: средний плеер"), () => Switch(CompactMode.Medium), 13);
        var side = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0), Children = { _pin, expand } };
        _title.FontSize = 12;
        _artist.FontSize = 11;
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0), Children = { _title, _artist } };
        var top = new DockPanel { LastChildFill = true, Height = 44 };
        var art = Art(44, 6);
        DockPanel.SetDock(art, Dock.Left);
        DockPanel.SetDock(side, Dock.Right);
        DockPanel.SetDock(transport, Dock.Right);
        top.Children.Add(art);
        top.Children.Add(side);
        top.Children.Add(transport);
        top.Children.Add(text);
        return new StackPanel
        {
            Margin = new Thickness(12, 3, 12, 3), Spacing = 3, VerticalAlignment = VerticalAlignment.Center,
            Children = { top, WaveRow(18, 34) },
        };
    }

    private Control BuildMedium()
    {
        // Строка значков сверху (Mac: на линии кнопок окна).
        _pin = CompactIcons.Button(CompactIcons.Pin, "", TogglePin);
        _eqButton = CompactIcons.Button("", L.T("Эквалайзер"), () => { });
        _eqButton.Content = MakeIcon("IconEq", 14);
        _eqButton.Flyout = new Flyout { Content = CompactEqualizer(), Placement = PlacementMode.Bottom };
        _sections = CompactIcons.Button(CompactIcons.Grid, L.T("Панель меток: что показывать"), () => { });
        _sections.Flyout = LiveMenu.Create(BuildSectionsMenu);
        _artButton = CompactIcons.Button(CompactIcons.Photo, "", ToggleArtwork);
        var settings = CompactIcons.Button(CompactIcons.Gear, L.T("Настройки…"), _main.OpenSettings); // просьба тестера 29.12
        var mini = CompactIcons.Button(CompactIcons.Pip, L.T("Мини-плеер"), () => Switch(CompactMode.Mini));
        var full = CompactIcons.Button(CompactIcons.Window, L.T("Полный плеер с медиатекой"), ShowFull);
        var minimize = CompactIcons.Button(CompactIcons.Minimize, L.T("Свернуть"), () => WindowState = WindowState.Minimized, 12);
        var close = CompactIcons.Button(CompactIcons.Close, L.T("Закрыть программу"), () => _ = _main.QuitFromCompactAsync(), 12);
        var iconRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(10, 3, 6, 0), Height = 28,
            Children =
            {
                _pin, _eqButton, _sections, _artButton, settings, mini, full,
                new Border { Width = 1, Height = 14, Background = new SolidColorBrush(Colors.White, 0.12), Margin = new Thickness(4, 0) },
                minimize, close,
            },
        };

        _shuffle.Content = MakeIcon("IconShuffle");
        _shuffle.Classes.Add("transport");
        ToolTip.SetTip(_shuffle, L.T("Перемешать"));
        _shuffle.Click += (_, _) => _player.Shuffle = !_player.Shuffle;
        _repeat.Content = _repeatIcon;
        _repeat.Classes.Add("transport");
        _repeat.Click += (_, _) => _player.Repeat = _player.Repeat.Next();
        _stopAfter.Content = MakeIcon("IconStopAfter");
        _stopAfter.Classes.Add("transport");
        ToolTip.SetTip(_stopAfter, L.T("Не переходить к следующему треку"));
        _stopAfter.Click += (_, _) => _player.StopAfterTrack = !_player.StopAfterTrack;
        _fade.Content = MakeIcon("IconFade");
        _fade.Classes.Add("transport");
        ToolTip.SetTip(_fade, L.T("Фейд: плавно остановить (правая кнопка — длина и вид)"));
        _fade.Click += (_, _) => { _player.ToggleFade(); _fade.IsChecked = _player.IsFading; };
        _fade.ContextMenu = _main.CreateFadeMenu();
        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center, // восемь кнопок помещаются и в самом узком окне
            Children =
            {
                _shuffle,
                Transport("IconPrevious", _player.Previous, L.T("Предыдущий")),
                Transport("IconPlay", _player.TogglePlayPause, L.T("Играть / пауза"), accent: true),
                Transport("IconStop", _player.Stop, L.T("Остановить")),
                Transport("IconNext", _player.Next, L.T("Следующий")),
                _repeat,
                _stopAfter,
                _fade,
            },
        };

        var device = CompactIcons.Button(CompactIcons.Device, L.T("Устройство вывода"), () => { });
        device.Flyout = _deviceMenu = LiveMenu.Create(BuildDeviceMenu);
        _auto.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4,
            Children = { CompactIcons.Icon(CompactIcons.Merge, 12), new TextBlock { Text = "AUTO", FontSize = 11, FontWeight = FontWeight.SemiBold } },
        };
        _auto.CornerRadius = new CornerRadius(12);
        _auto.Padding = new Thickness(10, 3);
        _auto.Click += (_, _) => _player.Automix = _player.Automix with { IsEnabled = !_player.Automix.IsEnabled };
        // Правая кнопка — режимы и настройки сведения, как в главном окне (отчёт 24bba8, 16.12).
        var autoMenu = new ContextMenu();
        _main.BuildAutomixMenu(autoMenu);
        autoMenu.Opening += (_, _) => _main.BuildAutomixMenu(autoMenu);
        _auto.ContextMenu = autoMenu;
        var speaker = CompactIcons.Icon(CompactIcons.Speaker, 14);
        speaker.Foreground = CompactIcons.Secondary;
        var volume = new DockPanel { LastChildFill = true, MaxWidth = 300, HorizontalAlignment = HorizontalAlignment.Stretch };
        var volumeRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 0, 0, 0), Children = { device, _auto } };
        DockPanel.SetDock(speaker, Dock.Left);
        DockPanel.SetDock(volumeRight, Dock.Right);
        speaker.Margin = new Thickness(0, 0, 6, 0);
        volume.Children.Add(speaker);
        volume.Children.Add(volumeRight);
        volume.Children.Add(_volume);

        _artBox = Art(150, 12);
        _title.FontSize = 16;
        _title.TextAlignment = TextAlignment.Center;
        _title.TextWrapping = TextWrapping.Wrap;
        _title.MaxLines = 2;
        _artist.FontSize = 13;
        _title.HorizontalAlignment = _artist.HorizontalAlignment = _album.HorizontalAlignment = HorizontalAlignment.Center;
        var info = new StackPanel { Spacing = 3, Children = { _title, _artist, _album } };

        _pads = new CompactCuePads(_player, (title, value) => InputWindow.Ask(this, title, L.T("Имя:"), value, L.T("Сохранить")));
        var top = new StackPanel
        {
            Spacing = 12, Margin = new Thickness(18, 0, 18, 14),
            Children = { _artBox, info, _badges, WaveRow(40, 40), _pads, controls, volume },
        };

        _panel = new CompactPlaylistPanel(_main, _player, this) { MinHeight = 160 };
        var divider = new Border { Height = 1, Background = new SolidColorBrush(Colors.White, 0.08) };
        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(iconRow, Dock.Top);
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(divider, Dock.Top);
        root.Children.Add(iconRow);
        root.Children.Add(top);
        root.Children.Add(divider);
        root.Children.Add(_panel);
        return root;
    }

    /// <summary>
    /// Компактный эквалайзер (как <c>CompactEqualizerPanel</c> на Mac): окно на 30 полос шире всего среднего плеера —
    /// здесь включение, пресет и сброс; «Все полосы…» открывает полное окно.
    /// </summary>
    internal StackPanel CompactEqualizer()
    {
        var enabled = new CheckBox { Content = L.T("Эквалайзер"), FontWeight = FontWeight.SemiBold };
        var preset = new ComboBox { Width = 220 };
        var updating = false;
        void Refresh()
        {
            updating = true;
            var eq = _player.Equalizer;
            enabled.IsChecked = eq.IsEnabled;
            var presets = _player.Presets;
            preset.ItemsSource = presets.Select(p => p.IsBuiltIn ? L.T(p.Name) : p.Name).ToList();
            preset.SelectedIndex = presets.ToList().FindIndex(p => p.Id == eq.PresetId);
            updating = false;
        }
        enabled.IsCheckedChanged += (_, _) => { if (!updating) _player.Equalizer = _player.Equalizer with { IsEnabled = enabled.IsChecked == true }; };
        preset.SelectionChanged += (_, _) =>
        {
            if (updating || preset.SelectedIndex < 0 || preset.SelectedIndex >= _player.Presets.Count) return;
            var p = _player.Presets[preset.SelectedIndex];
            _player.Equalizer = _player.Equalizer with { Gains = (float[])p.Gains.Clone(), Preamp = p.Preamp, PresetId = p.Id, IsEnabled = true };
            Refresh();
        };
        var reset = new Button { Content = L.T("Сбросить") };
        reset.Click += (_, _) => { _player.Equalizer = _player.Equalizer with { Gains = new float[30], Preamp = 0, PresetId = "flat" }; Refresh(); };
        var all = new Button { Content = L.T("Все полосы…") };
        all.Click += (_, _) => _main.OpenEqualizer();
        var panel = new StackPanel
        {
            Spacing = 10, Margin = new Thickness(4), Width = 240,
            Children = { enabled, preset, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { reset, all } } },
        };
        panel.AttachedToVisualTree += (_, _) => Refresh();
        Refresh();
        return panel;
    }

    // ── Меню ──────────────────────────────────────────────────────────────────

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        void Add(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add(L.T("Полный плеер"), ShowFull);
        Add(L.T("Средний плеер"), () => Switch(CompactMode.Medium), _mode != CompactMode.Medium);
        Add(L.T("Мини-плеер"), () => Switch(CompactMode.Mini), _mode != CompactMode.Mini);
        menu.Items.Add(new Separator());
        var top = new MenuItem { Header = L.T("Поверх всех окон"), ToggleType = MenuItemToggleType.CheckBox };
        top.Click += (_, _) => TogglePin();
        menu.Opening += (_, _) => top.IsChecked = Topmost;
        menu.Items.Add(top);
        menu.Items.Add(new Separator());
        Add(L.T("Настройки…"), _main.OpenSettings);
        Add(L.T("Выйти из программы"), () => _ = _main.QuitFromCompactAsync());
        return menu;
    }

    private void BuildSectionsMenu(MenuFlyout menu)
    {
        menu.Items.Clear();
        var prefs = _main.CompactPrefs;
        var master = new MenuItem { Header = L.T("Панель меток"), ToggleType = MenuItemToggleType.CheckBox, IsChecked = prefs.ShowCuePads };
        master.Click += (_, _) => ApplyPrefs(_main.CompactPrefs with { ShowCuePads = !_main.CompactPrefs.ShowCuePads });
        menu.Items.Add(master);
        menu.Items.Add(new Separator());
        foreach (var (section, title) in new[]
                 {
                     (CompactPrefs.Hot, L.T("Метки (HOT CUE)")), (CompactPrefs.Loop, L.T("Петля")),
                     (CompactPrefs.BeatJump, "Beat Jump"), (CompactPrefs.Saved, L.T("Сохранённые петли")),
                 })
        {
            var item = new MenuItem
            {
                Header = title, ToggleType = MenuItemToggleType.CheckBox, IsChecked = prefs.Has(section), IsEnabled = prefs.ShowCuePads,
            };
            item.Click += (_, _) => ToggleSection(section);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var artist = new MenuItem { Header = L.T("Исполнитель в списке"), ToggleType = MenuItemToggleType.CheckBox, IsChecked = !prefs.HideListArtist };
        artist.Click += (_, _) => ApplyPrefs(_main.CompactPrefs with { HideListArtist = !_main.CompactPrefs.HideListArtist });
        menu.Items.Add(artist);
    }

    private MenuFlyout? _deviceMenu;

    /// <summary>Список устройств пришёл, когда меню уже открыто.</summary>
    private void OnDevicesChanged()
    {
        if (_deviceMenu is { IsOpen: true } menu) BuildDeviceMenu(menu);
    }

    internal void BuildDeviceMenu(MenuFlyout menu)
    {
        menu.Items.Clear();
        var current = _player.PreferredDevice;
        var system = new MenuItem { Header = L.T("Как в системе"), ToggleType = MenuItemToggleType.Radio, IsChecked = current == null };
        system.Click += (_, _) => _player.PreferredDevice = null;
        menu.Items.Add(system);
        var devices = _player.DeviceNames();
        if (devices.Count > 0 || !_player.DevicesKnown) menu.Items.Add(new Separator());
        foreach (var name in devices)
        {
            var item = new MenuItem { Header = name, ToggleType = MenuItemToggleType.Radio, IsChecked = name == current };
            item.Click += (_, _) => _player.PreferredDevice = name;
            menu.Items.Add(item);
        }
        if (!_player.DevicesKnown) menu.Items.Add(new MenuItem { Header = "…", IsEnabled = false }); // список ещё читается
    }

    /// <summary>Правый щелчок по волне (как на Mac): перейти к метке, удалить её, поставить метку здесь.</summary>
    private void BuildWaveMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        if (!_player.IsLoaded || _player.Duration.TotalSeconds <= 0) { menu.Items.Add(new MenuItem { Header = L.T("Трек не выбран"), IsEnabled = false }); return; }
        void Add(ItemsControl parent, string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            parent.Items.Add(item);
        }
        if (_wave.CueAt(_waveMenuPoint) is { } cue)
        {
            var slot = cue.Slot;
            Add(menu, L.F("Перейти к метке {0}", slot + 1), () => _player.TriggerHotCue(slot));
            Add(menu, L.F("Удалить метку {0}", slot + 1), () => _player.DeleteCue(CueKind.Hot, slot));
            menu.Items.Add(new Separator());
        }
        var time = _wave.Bounds.Width > 0 ? Math.Clamp(_waveMenuPoint.X / _wave.Bounds.Width, 0, 1) * _player.Duration.TotalSeconds : 0;
        var set = new MenuItem { Header = L.T("Поставить метку здесь") };
        for (var i = 0; i < CuePoint.SlotCount; i++)
        {
            var slot = i;
            Add(set, L.F("Метка {0}", slot + 1) + (_player.Cue(CueKind.Hot, slot) != null ? " ●" : ""), () => _player.SetHotCue(slot, time));
        }
        menu.Items.Add(set);
    }

    // ── Настройки окна ────────────────────────────────────────────────────────

    /// <summary>Настройки поменяли снаружи (меню «Вид → Компактный плеер поверх всех окон»).</summary>
    internal void ReapplyPrefs() => ApplyPrefs(_main.CompactPrefs, save: false);

    private void ApplyPrefs(CompactPrefs prefs, bool save = true)
    {
        if (save) _main.CompactPrefs = prefs;
        Topmost = _mode == CompactMode.Mini ? prefs.MiniOnTop : prefs.MediumOnTop;
        if (_pin != null)
        {
            CompactIcons.SetOn(_pin, Topmost);
            ToolTip.SetTip(_pin, Topmost ? L.T("Не держать поверх окон") : L.T("Держать поверх всех окон"));
        }
        if (_mode != CompactMode.Medium) return;
        if (_artBox != null) _artBox.IsVisible = !prefs.HideArtwork;
        if (_artButton != null)
        {
            CompactIcons.SetOn(_artButton, !prefs.HideArtwork);
            ToolTip.SetTip(_artButton, prefs.HideArtwork ? L.T("Показать обложку") : L.T("Скрыть обложку — больше места под список"));
        }
        if (_pads != null)
        {
            _pads.ApplySections(prefs);
            _pads.IsVisible = prefs.ShowCuePads && prefs.Sections.Length > 0;
        }
        _panel?.ShowArtist(!prefs.HideListArtist);
        if (_sections != null) CompactIcons.SetOn(_sections, prefs.ShowCuePads);
    }

    private readonly Avalonia.Threading.DispatcherTimer _placeTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _placed;

    /// <summary>Окно передвинули или растянули: место запоминается, когда движение закончилось.</summary>
    private void PlaceMoved()
    {
        if (!_placed || WindowState != WindowState.Normal) return;
        _placeTimer.Stop();
        _placeTimer.Start();
    }

    internal void SavePlace()
    {
        _placeTimer.Stop();
        if (!_placed || WindowState != WindowState.Normal || !_main.CompactPrefsLoaded) return;
        var prefs = _main.CompactPrefs;
        double[] place = _mode == CompactMode.Mini ? [Position.X, Position.Y] : [Position.X, Position.Y, ClientSize.Width, ClientSize.Height];
        var before = _mode == CompactMode.Mini ? prefs.MiniPlace : prefs.MediumPlace;
        if (before != null && before.SequenceEqual(place)) return;
        _main.CompactPrefs = _mode == CompactMode.Mini ? prefs with { MiniPlace = place } : prefs with { MediumPlace = place };
    }

    /// <summary>
    /// Прежнее место, если окно там достанешь мышью: его верхняя полоса видна на одном из экранов (второй монитор могли
    /// отключить). Иначе null — место по умолчанию.
    /// </summary>
    internal static (PixelPoint At, PixelRect Area, double Scale)? UsablePlace(double[]? place, double width, IEnumerable<(PixelRect Area, double Scale)> screens)
    {
        if (place is not { Length: >= 2 } || !place.All(double.IsFinite) || place.Any(v => Math.Abs(v) > 100_000)) return null;
        var at = new PixelPoint((int)place[0], (int)place[1]);
        foreach (var (area, scale) in screens)
        {
            var bar = new PixelRect(at.X, at.Y, (int)(width * scale), (int)(40 * scale));
            var seen = area.Intersect(bar);
            if (seen.Width >= 100 * scale && seen.Height >= 20 * scale) return (at, area, scale);
        }
        return null;
    }

    private void PlaceOnScreen()
    {
        try
        {
            var saved = _mode == CompactMode.Mini ? _main.CompactPrefs.MiniPlace : _main.CompactPrefs.MediumPlace;
            var sized = _mode == CompactMode.Medium && saved is { Length: 4 };
            if (UsablePlace(saved, sized ? saved![2] : Width, Screens.All.Select(s => (s.WorkingArea, s.Scaling))) is not { } place)
            {
                PlaceByDefault();
                return;
            }
            // Сначала место, потом размер: переход на экран с другим масштабом пересчитывает размер окна.
            Position = place.At;
            if (!sized) return;
            // Окно с большого монитора на маленьком: низ со списком не должен уйти за край экрана.
            Width = Math.Clamp(saved![2], MinWidth, Math.Max(MinWidth, place.Area.Width / place.Scale));
            Height = Math.Clamp(saved[3], MinHeight, Math.Max(MinHeight, (place.Area.Bottom - Math.Max(place.At.Y, place.Area.Y)) / place.Scale));
        }
        finally { _placed = true; }
    }

    /// <summary>Мини-плеер — в правый верхний угол экрана; средний — не выше экрана.</summary>
    private void PlaceByDefault()
    {
        if (Screens.ScreenFromWindow(this) is not { } screen) return;
        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        if (_mode == CompactMode.Mini)
        {
            var w = (int)Math.Ceiling(Width * scale);
            Position = new PixelPoint(area.Right - w - (int)(16 * scale), area.Y + (int)(16 * scale));
        }
        else if (Height * scale > area.Height - 40 * scale)
        {
            Height = Math.Max(MinHeight, area.Height / scale - 40);
            Position = new PixelPoint(Position.X, area.Y + (int)(20 * scale));
        }
    }

    private static bool IsInteractive(object? source)
    {
        for (var v = source as Visual; v != null; v = v.GetVisualParent())
            if (v is Button or ToggleButton or Slider or TextBox or ListBoxItem or ListBox or ComboBox or CompactWaveView or ScrollBar or MenuItem)
                return true;
        return false;
    }

    private bool _pressClosedMenu;

    /// <summary>Закрыть открытые меню правой кнопки — окна и его частей. true — было что закрывать.</summary>
    private bool CloseOpenMenus()
    {
        var open = this.GetVisualDescendants().OfType<Control>().Prepend(this)
            .Select(c => c.ContextMenu).OfType<ContextMenu>().Where(m => m.IsOpen).ToList();
        foreach (var menu in open) menu.Close();
        return open.Count > 0;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (MainWindow.SettingsGesture.Matches(e)) { _main.OpenSettings(); e.Handled = true; return; }
        var ctrl = e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta;
        if (ctrl && e.Key == Key.F && _panel != null) { _panel.FocusSearch(); e.Handled = true; return; }
        if (e.Source is TextBox) return;
        if (_main.HandleWindowHotkey(e)) { e.Handled = true; return; }
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None) { _player.TogglePlayPause(); e.Handled = true; }
    }

    private void Switch(CompactMode mode)
    {
        ReturnToFull = false;
        _main.ShowCompact(mode);
    }

    internal void ShowFull()
    {
        ReturnToFull = true;
        _main.HoldOwnedWindows(this);
        Close();
    }

    // ── Обновление ────────────────────────────────────────────────────────────

    public void SetArtwork(Bitmap? bitmap) => _art.Source = bitmap;

    private void RefreshCues()
    {
        _cuesDuration = _player.Duration.TotalSeconds;
        _wave.SetCues(_player.IsLoaded ? _player.Cues : [], _cuesDuration, _player.ActiveLoop);
    }

    public void Refresh()
    {
        var track = _player.CurrentTrack;
        _title.Text = track?.DisplayTitle ?? L.T("Трек не выбран");
        var placeholder = ArtworkPlaceholder.Brush(Donskikh.Core.Library.ArtworkSeed.For(track));
        _artFrames.RemoveAll(f => f.Parent?.Parent == null);
        foreach (var frame in _artFrames) frame.Background = placeholder;
        _artist.Text = track?.DisplayArtist ?? L.T("Откройте медиатеку, чтобы выбрать трек");
        _album.Text = track?.Album ?? "";
        _album.IsVisible = !string.IsNullOrEmpty(track?.Album);
        if (track?.Id != _trackShown || track == null)
        {
            _trackShown = track?.Id;
            _badges.Children.Clear();
            if (track != null)
            {
                if (track.MixBpm is > 0 and var bpm)
                    _badges.Children.Add(CompactIcons.Capsule($"{Math.Round(bpm)} BPM", (CompactIcons.Accent as ISolidColorBrush)?.Color));
                if (CompactIcons.KeyBadge(track.CamelotKey, track.DisplayKey) is { } key) _badges.Children.Add(key);
                var format = string.Join(" · ", new[] { track.Format, track.BitrateText }.Where(s => !string.IsNullOrEmpty(s)));
                if (format.Length > 0) _badges.Children.Add(CompactIcons.Capsule(format, null));
            }
        }
        _badges.IsVisible = _badges.Children.Count > 0;
        _playIcon.Data = CompactIcons.Res(_player.IsPlaying ? "IconPause" : "IconPlay") as Geometry;
        _wave.Levels = _player.CurrentWaveform;
        _art.Source = _main.CurrentArtwork;
        _shuffle.IsChecked = _player.Shuffle;
        _stopAfter.IsChecked = _player.StopAfterTrack;
        _fade.IsChecked = _player.IsFading;
        _repeat.IsChecked = _player.Repeat != RepeatMode.Off;
        _repeatIcon.Data = CompactIcons.Res(_player.Repeat == RepeatMode.One ? "IconRepeatOne" : "IconRepeat") as Geometry;
        ToolTip.SetTip(_repeat, _player.Repeat.Title());
        _auto.IsChecked = _player.Automix.IsEnabled;
        ToolTip.SetTip(_auto, _player.Automix.IsEnabled ? L.T("Автосведение включено") : L.T("Автосведение"));
        if (_eqButton != null)
        {
            CompactIcons.SetOn(_eqButton, _player.Equalizer.IsEnabled);
            ToolTip.SetTip(_eqButton, _player.Equalizer.IsEnabled ? L.T("Эквалайзер включён") : L.T("Эквалайзер"));
        }
        _updating = true;
        _volume.Value = _player.Volume;
        _updating = false;
        RefreshCues();
        if (!_player.IsLoaded) { _elapsed.Text = "0:00"; _remaining.Text = "-0:00"; _wave.Progress = 0; _wave.Incoming = null; }
        _panel?.Refresh();
    }

    public void UpdatePosition(TimeSpan position, TimeSpan duration, IncomingWave? incoming = null)
    {
        _wave.Incoming = incoming;
        if (!_wave.IsDragging) _wave.Progress = duration.TotalSeconds > 0 ? position.TotalSeconds / duration.TotalSeconds : 0;
        if (Math.Abs(duration.TotalSeconds - _cuesDuration) > 0.01) RefreshCues();
        _elapsed.Text = MainWindow.Format(position);
        _remaining.Text = "-" + MainWindow.Format(duration - position);
        _playIcon.Data = CompactIcons.Res(_player.IsPlaying ? "IconPause" : "IconPlay") as Geometry;
    }
}
