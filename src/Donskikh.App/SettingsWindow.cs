using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Donskikh.Core;
using Donskikh.Core.Mixing;
using Donskikh.Core.Sound;

namespace Donskikh.App;

/// <summary>
/// Окно «Настройки» (0.21.0) — как <c>SettingsView</c> на Mac: вкладки «Основные», «Воспроизведение»,
/// «Автосведение», «Клавиши», «Контроллер», «Медиатека». Сюда собраны окна «Автосведение», «Горячие клавиши»,
/// «Резервные копии», ReplayGain из окна эквалайзера и галочки из «Меню ▾» и «DJ ▾». Изменения действуют сразу.
/// </summary>
public sealed class SettingsWindow : Window
{
    public enum Tab { General, Playback, Automix, Keys, Controller, Library }

    private readonly MainWindow _owner;
    private readonly PlayerController _player;
    private readonly TabControl _tabs = new() { Padding = new Thickness(0) };
    private readonly Dictionary<Tab, TabItem> _items = [];
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private HotkeysSettingsPanel? _hotkeys;
    private bool _updating;

    public SettingsWindow(MainWindow owner)
    {
        _owner = owner;
        _player = owner.Player ?? throw new InvalidOperationException("Плеер ещё не создан");
        Title = L.T("Настройки");
        Width = 720;
        Height = 760;
        MinWidth = 600;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush("Background", Brushes.Black);
        Add(Tab.General, L.T("Основные"), BuildGeneral);
        Add(Tab.Playback, L.T("Воспроизведение"), BuildPlayback);
        Add(Tab.Automix, L.T("Автосведение"), () => _owner.CreateAutomixPanel());
        Add(Tab.Keys, L.T("Клавиши"), () => _hotkeys = new HotkeysSettingsPanel(_owner));
        Add(Tab.Controller, L.T("Контроллер"), BuildController);
        Add(Tab.Library, L.T("Медиатека"), BuildLibrary);
        _tabs.ItemsSource = _items.Values.ToList();
        _tabs.SelectionChanged += (_, _) => _hotkeys?.CancelRecording();
        // Ушли из окна — запись сочетания прекращается (иначе следующая клавиша в другом окне ушла бы сюда).
        Deactivated += (_, _) => _hotkeys?.CancelRecording();
        Content = _tabs;
        _statusTimer.Tick += (_, _) => StatusTick?.Invoke();
        _statusTimer.Start();
        _player.DevicesChanged += OnDevicesChanged;
        Closed += (_, _) => { _statusTimer.Stop(); _player.DevicesChanged -= OnDevicesChanged; };
    }

    /// <summary>Раз в секунду: состояние контроллера и другое живое.</summary>
    private event Action? StatusTick;

    internal Tab SelectedTab => _items.First(i => i.Value == _tabs.SelectedItem).Key;

    internal void Select(Tab tab) => _tabs.SelectedItem = _items[tab];

    internal TabItem TabFor(Tab tab) => _items[tab];

    private void Add(Tab tab, string title, Func<Control> build)
    {
        var item = new TabItem { Header = title, FontSize = 14 };
        Control? content = null;
        // Вкладка строится при первом показе (медиатека читает базу, клавиши — список действий).
        item.PropertyChanged += (_, e) =>
        {
            if (e.Property != TabItem.IsSelectedProperty || item.IsSelected != true || content != null) return;
            content = build();
            item.Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new Border { Padding = new Thickness(24, 16, 24, 24), Child = content },
            };
        };
        _items[tab] = item;
    }

    // ── Общие детали оформления (как Form .grouped на Mac) ─────────────────────

    private static IBrush Brush(string key, IBrush fallback) => Application.Current?.FindResource(key) as IBrush ?? fallback;

    private static TextBlock Note(string text) => new() { Text = text, FontSize = 12, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };

    /// <summary>Раздел: заголовок, карточка со строками через черту, сноска.</summary>
    private static Control Section(string title, string? footer, params Control[] rows)
    {
        var card = new StackPanel();
        for (var i = 0; i < rows.Length; i++)
        {
            if (i > 0)
            {
                var line = new Border { Height = 1, Background = new SolidColorBrush(Color.Parse("#33383D")), Margin = new Thickness(0, 8) };
                // Скрытая строка (например, «Каналы» у двухканальной карты) — без лишней черты.
                line[!IsVisibleProperty] = rows[i][!IsVisibleProperty];
                card.Children.Add(line);
            }
            card.Children.Add(rows[i]);
        }
        var section = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 22) };
        section.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeight.SemiBold });
        section.Children.Add(new Border
        {
            Background = Brush("Surface", Brushes.DimGray), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 12), Child = card,
        });
        if (footer != null) section.Children.Add(Note(footer));
        return section;
    }

    /// <summary>Строка «подпись — элемент справа».</summary>
    private static Control Row(string label, Control right, string? tip = null)
    {
        var row = new DockPanel { LastChildFill = true };
        right.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0) };
        row.Children.Add(text);
        if (tip != null) ToolTip.SetTip(row, tip);
        return row;
    }

    /// <summary>Переключатель (как Toggle на Mac): подпись слева, выключатель справа, под ним пояснение.</summary>
    private Control Toggle(string label, bool value, Action<bool> set, string? note = null)
    {
        var toggle = new ToggleSwitch { IsChecked = value, OnContent = "", OffContent = "", MinWidth = 0 };
        AutomationProperties(toggle, label);
        toggle.IsCheckedChanged += (_, _) => { if (!_updating) set(toggle.IsChecked == true); };
        var row = Row(label, toggle);
        return note == null ? row : new StackPanel { Spacing = 6, Children = { row, Note(note) } };
    }

    private static void AutomationProperties(Control control, string name) => Avalonia.Automation.AutomationProperties.SetName(control, name);

    private ComboBox Picker(IEnumerable<string> items, int selected, Action<int> set, double minWidth = 220)
    {
        var box = new ComboBox { ItemsSource = items.ToList(), SelectedIndex = selected, MinWidth = minWidth };
        box.SelectionChanged += (_, _) => { if (!_updating && box.SelectedIndex >= 0) set(box.SelectedIndex); };
        return box;
    }

    /// <summary>Кнопка с долгим делом (база, диалоги): ошибка — в журнал и в окно, программа не падает.</summary>
    private Button Action(string title, Func<Task> click)
    {
        var button = new Button { Content = title };
        button.Click += async (_, _) =>
        {
            try { await click(); }
            catch (Exception ex)
            {
                AppLog.Error($"Настройки: «{title}» не выполнено", ex);
                await MessageWindow.Show(this, title, ex.Message);
            }
        };
        return button;
    }

    private static Button Action(string title, Action click)
    {
        var button = new Button { Content = title };
        button.Click += (_, _) => click();
        return button;
    }

    // ── Основные ──────────────────────────────────────────────────────────────

    private Control BuildGeneral()
    {
        var ui = UiSettings.Load();
        var page = new StackPanel();

        // Язык — сеткой в два столбца, как на Mac.
        var languages = new UniformGrid { Columns = 2 };
        foreach (var lang in L.All)
        {
            var radio = new RadioButton { Content = lang.NativeName, GroupName = "settings-language", IsChecked = lang.Code == ui.Language || ui.Language == null && lang.Code == L.Current, Margin = new Thickness(0, 2) };
            radio.IsCheckedChanged += async (_, _) => { if (!_updating && radio.IsChecked == true) await _owner.ChangeLanguageFromSettingsAsync(lang.Code); };
            languages.Children.Add(radio);
        }
        page.Children.Add(Section(L.T("Язык"), L.T("Язык изменится после перезапуска плеера. Очередь, место в треке и настройки сохранятся."), languages));

        var follow = new[] { UiSettings.FollowCenter, UiSettings.FollowIfHidden, UiSettings.FollowOff };
        page.Children.Add(Section(L.T("Выход"), L.T("При закрытии окна плеера. Можно отключить и в самом вопросе — «Больше не спрашивать»."),
            Toggle(L.T("Спрашивать «Закрыть плеер?» при выходе"), ui.ConfirmQuit, v => Save(s => s with { ConfirmQuit = v })),
            Row(L.T("Играющий трек в списке"), Picker([L.T("В центре списка"), L.T("Показывать, только если не виден"), L.T("Не прокручивать")],
                Math.Max(0, Array.IndexOf(follow, ui.FollowPlaying)), i => Save(s => s with { FollowPlaying = follow[i] })))));

        var donor = MainWindow.Donor.IsConfirmed;
        page.Children.Add(Section(L.T("Поддержать разработку"), null,
            Note(L.T("Если плеер оказался полезен, вы можете поддержать его развитие добровольным донатом.")),
            new WrapPanel
            {
                ItemSpacing = 8, LineSpacing = 8,
                Children =
                {
                    Action(L.T("Поддержать проект"), () => Open(AuthorChannel.DonationUrl)),
                    Action(L.T("Стать доном (VK Donut)…"), () => Open(AuthorChannel.DonutUrl)),
                    Action(donor ? L.T("Вы — дон сообщества") : L.T("Я дон — подтвердить…"), () => _owner.OpenDonor(DonorWindow.Mode.Confirm)),
                    Action(L.T("Telegram-канал автора"), () => Open(AuthorChannel.Url)),
                },
            }));

        var sizes = UiSettings.ListTextSizes;
        page.Children.Add(Section(L.T("Оформление"), L.T("Плеер пока только в тёмном оформлении."),
            Row(L.T("Размер текста в списке"), Picker(sizes.Select(s => L.T(s.Title)), Array.FindIndex(sizes, s => s.Size == ui.ListTextSizeClamped),
                i => _owner.SetListTextSize(sizes[i].Size))),
            Toggle(L.T("Ход трека на значке в панели задач"), ui.TaskbarProgress, v => { Save(s => s with { TaskbarProgress = v }); TaskbarProgress.Enabled = v; },
                L.T("Цвет полосы задаёт Windows, на паузе он другой."))));

        page.Children.Add(BuildColorScheme());

        var defaultApp = Action(L.T("Сделать DONSKIKH Media Player проигрывателем по умолчанию"), MainWindow.OpenDefaultAppsSettings);
        defaultApp.IsEnabled = OperatingSystem.IsWindows();
        page.Children.Add(Section(L.T("Проигрыватель по умолчанию"),
            L.T("Откроются параметры Windows «Приложения по умолчанию»: выберите DONSKIKH Media Player для нужных форматов. Файлы не меняются."), defaultApp));

        var state = AppState.Load();
        var version = new TextBlock { Text = L.F("Версия {0}", UpdateService.Version), Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center };
        var check = Action(L.T("Проверить сейчас"), () => _ = _owner.CheckForUpdatesAsync());
        var versionRow = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(check, Dock.Right);
        versionRow.Children.Add(check);
        versionRow.Children.Add(version);
        page.Children.Add(Section(L.T("Обновления"), L.T("Обновления Windows доступны по подтверждённому ключу дона."),
            Toggle(L.T("Проверять обновления автоматически"), state.AutomaticChecks, v => AppState.Update(s => s with { AutomaticChecks = v })),
            versionRow));
        return page;
    }

    private static void Save(Func<UiSettings, UiSettings> change) => change(UiSettings.Load()).Save();

    private static void Open(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { AppLog.Error($"Не открылась ссылка {url}", ex); }
    }

    /// <summary>
    /// «Цветовая схема» как на Mac: карточки-образцы схем, кружки оттенка, фон, «Вернуть стандартные». Применяется сразу.
    /// </summary>
    private Control BuildColorScheme()
    {
        var host = new StackPanel { Spacing = 12 };
        void Rebuild()
        {
            var theme = UiSettings.Load().Theme;
            host.Children.Clear();
            var cards = new UniformGrid { Columns = 4 };
            foreach (var scheme in ThemeSettings.Schemes)
            {
                var preview = ThemeSettings.Default(scheme.Id);
                var selected = scheme.Id == theme.Preset;
                var card = new Button
                {
                    Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent,
                    BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(10),
                    BorderBrush = selected ? new SolidColorBrush(ThemeSettings.ColorOf(theme.AccentRgb)) : new SolidColorBrush(Color.Parse("#3A3F44")),
                    Content = new StackPanel
                    {
                        Children =
                        {
                            new Border
                            {
                                Height = 54, CornerRadius = new CornerRadius(8, 8, 0, 0), Background = new SolidColorBrush(ThemeSettings.ColorOf(preview.WindowRgb)),
                                Child = new StackPanel
                                {
                                    Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(10), VerticalAlignment = VerticalAlignment.Bottom,
                                    Children =
                                    {
                                        new Border { Width = 26, Height = 10, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(ThemeSettings.ColorOf(preview.AccentRgb)) },
                                        new Border { Width = 40, Height = 10, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)) },
                                    },
                                },
                            },
                            new TextBlock { Text = scheme.Title, Margin = new Thickness(10, 6), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis },
                        },
                    },
                };
                AutomationProperties(card, scheme.Title);
                card.Click += (_, _) => { _owner.ApplyThemeLive(ThemeSettings.Default(scheme.Id)); Rebuild(); };
                cards.Children.Add(card);
            }
            host.Children.Add(cards);

            var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var accent in theme.CurrentScheme.Accents)
            {
                var on = accent.Id == theme.AccentId;
                var dot = new Button
                {
                    Width = 24, Height = 24, MinWidth = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(12),
                    Background = new SolidColorBrush(ThemeSettings.ColorOf(accent.Rgb)),
                    BorderBrush = on ? Brushes.White : Brushes.Transparent, BorderThickness = new Thickness(2),
                };
                ToolTip.SetTip(dot, accent.Name);
                AutomationProperties(dot, accent.Name);
                dot.Click += (_, _) => { _owner.ApplyThemeLive(UiSettings.Load().Theme with { AccentId = accent.Id }); Rebuild(); };
                swatches.Children.Add(dot);
            }
            var accentName = (theme.CurrentScheme.Accents.FirstOrDefault(a => a.Id == theme.AccentId) ?? theme.CurrentScheme.Accents[0]).Name;
            swatches.Children.Add(new TextBlock { Text = accentName, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center, MinWidth = 90 });
            host.Children.Add(Row(L.T("Оттенок"), swatches));

            var tones = ThemeSettings.Backgrounds;
            host.Children.Add(Row(L.T("Фон"), Picker(tones.Select(t => t.Title), Math.Max(0, Array.FindIndex(tones, t => t.Id == theme.Background)),
                i => { _owner.ApplyThemeLive(UiSettings.Load().Theme with { Background = tones[i].Id }); Rebuild(); })));

            var reset = Action(L.T("Вернуть стандартные"), () => { _owner.ApplyThemeLive(ThemeSettings.Default(theme.Preset)); Rebuild(); });
            reset.IsEnabled = theme != ThemeSettings.Default(theme.Preset);
            var restart = Action(L.T("Перезапустить сейчас"), _owner.RestartNow);
            host.Children.Add(new DockPanel
            {
                LastChildFill = false,
                Children = { reset.Docked(Dock.Left), restart.Docked(Dock.Right) },
            });
        }
        Rebuild();
        return Section(L.T("Цветовая схема"),
            L.T("Цвета меняются сразу. Часть главного окна (панели и таблица) перекрасится после перезапуска плеера."), host);
    }

    // ── Воспроизведение ──────────────────────────────────────────────────────

    private Control BuildPlayback()
    {
        var page = new StackPanel();
        var balance = new Slider { Minimum = -1, Maximum = 1, Value = _player.Balance, Width = 260, TickFrequency = 0.05, IsSnapToTickEnabled = true };
        balance.ValueChanged += (_, _) => { if (!_updating) _player.Balance = (float)balance.Value; };
        var center = Action(L.T("По центру"), () => balance.Value = 0);
        page.Children.Add(Section(L.T("Баланс каналов"), null,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right,
                Children = { new TextBlock { Text = L.T("Л"), VerticalAlignment = VerticalAlignment.Center }, balance, new TextBlock { Text = L.T("П"), VerticalAlignment = VerticalAlignment.Center } } },
            Row(L.T("Центр"), center)));

        page.Children.Add(BuildOutput());

        page.Children.Add(Section(L.T("Переходы между треками"), null,
            Toggle(L.T("Не переходить к следующему треку"), _player.StopAfterTrack, v => _player.StopAfterTrack = v,
                L.T("Трек доиграл — плеер останавливается на нём. Следующий — кнопкой «Вперёд» или двойным щелчком. Повтор одного трека по-прежнему повторяет.")),
            Toggle(L.T("Без паузы между треками (gapless)"), _player.Gapless, v => _player.Gapless = v,
                L.T("Следующий трек вступает точно в момент окончания текущего — альбомы с непрерывным звуком и треки из CUE играют без разрывов. Когда включено автосведение, переходы делает оно."))));

        page.Children.Add(Section(L.T("Фейд"), L.T("Кнопка «Фейд» плавно глушит трек и останавливает его; следующий не вступает. Нажать ещё раз, пока трек затихает, — вернуть звук."),
            Row(L.T("За сколько затихает"), Picker(FadeCurves.SecondsOptions.Select(s => L.F("{0:0} с", s)), Array.IndexOf(FadeCurves.SecondsOptions, _player.FadeSeconds),
                i => _player.FadeSeconds = FadeCurves.SecondsOptions[i], 120)),
            Row(L.T("Чем глушить"), Picker(FadeCurves.All.Select(k => k.Title()), Array.IndexOf(FadeCurves.All, _player.FadeKind),
                i => _player.FadeKind = FadeCurves.All[i], 160))));

        page.Children.Add(Section(L.T("Тишина и метки"), null,
            Toggle(L.T("Сразу записывать метки в теги файла"), _player.WriteCuesToTags, _player.SetWriteCuesToTags,
                L.T("Метки и сохранённые петли записываются в файл (MP3, FLAC — в формате Serato) сразу после установки, изменения или удаления: при переносе файла в Serato DJ они уже на месте. Звук файла не меняется. Выключено — метки хранятся только в медиатеке плеера.")),
            Toggle(L.T("Пропускать тишину в начале и в конце треков"), _player.SkipSilence, v => _player.SkipSilence = v,
                L.T("Трек начинается с первого звука, а на тишине в конце сразу вступает следующий. Работает после анализа трека, со следующего трека. Границы, заданные вручную, главнее.")),
            Toggle(L.T("Ставить метки точно на долю"), _player.QuantizeCues, _player.SetQuantizeCues,
                L.T("Метка (hot cue) встаёт на ближайший удар сетки — даже если нажать чуть раньше или позже. Нужен анализ трека (BPM и сетка).")),
            Toggle(L.T("Метки и петли (панель над плеером)"), _owner.CuePadsShown, _owner.ShowCuePads)));

        page.Children.Add(BuildReplayGain());
        return page;
    }

    /// <summary>Обновить списки устройств на странице (список пришёл позже, выбранное не открылось).</summary>
    private Action? _refillOutput;
    private void OnDevicesChanged() => _refillOutput?.Invoke();

    /// <summary>Устройство вывода, пара каналов и предпрослушка (как «Вывод звука» и «Предпрослушка» на Mac).</summary>
    private Control BuildOutput()
    {
        IReadOnlyList<string> names = [];
        var pairs = new ComboBox { MinWidth = 160 };
        var previewPairs = new ComboBox { MinWidth = 160 };
        var reading = Note("…"); // список ещё читается: карта отвечает медленно
        void FillPairs(ComboBox box, int channels, int selected)
        {
            box.IsVisible = channels > 2;
            box.ItemsSource = Enumerable.Range(0, Math.Max(1, channels / 2)).Select(i => L.F("Каналы {0}–{1}", 2 * i + 1, 2 * i + 2)).ToList();
            box.SelectedIndex = Math.Min(selected, Math.Max(0, channels / 2 - 1));
        }
        int Channels(string? name) => name != null ? _player.ChannelsOf(name) : 2;
        void FillMainPairs() => Silently(() => FillPairs(pairs, Channels(_player.PreferredDevice), _player.ChannelPair));
        // Выбранная пара видна, даже если карта сейчас её не показывает: прослушка в неё откажет, и здесь её меняют.
        void FillPreviewPairs() => Silently(() =>
            FillPairs(previewPairs, Math.Max(Channels(_player.PreviewDevice), 2 * (_player.PreviewPair + 1)), _player.PreviewPair));
        void Silently(Action fill)
        {
            var was = _updating;
            _updating = true;
            try { fill(); }
            finally { _updating = was; }
        }
        var shown = new StackPanel { Spacing = 4 };
        void FillShown()
        {
            shown.Children.Clear();
            foreach (var name in _player.Devices().Select(d => d.Name).Distinct())
            {
                var chosen = _player.IsChosenOutput(name);
                var box = new CheckBox { Content = name, IsChecked = chosen || !_player.IsOutputHidden(name), IsEnabled = !chosen };
                box.IsCheckedChanged += (_, _) => _player.SetOutputHidden(name, box.IsChecked != true);
                shown.Children.Add(box);
            }
            if (shown.Children.Count == 0) shown.Children.Add(Note(_player.DevicesKnown ? L.T("Устройства не найдены") : "…"));
        }
        var device = Picker([], 0, index => { _player.PreferredDevice = index == 0 ? null : names[index - 1]; FillMainPairs(); FillShown(); }, 260);
        var previewDevice = Picker([], 0, index => { _player.PreviewDevice = index == 0 ? null : names[index - 1]; FillPreviewPairs(); FillShown(); }, 260);
        void Fill() => Silently(() =>
        {
            var defaultName = _player.Devices().FirstOrDefault(d => d.IsDefault).Name;
            names = _player.DeviceNames();
            int IndexOf(string? name) => name == null ? 0 : names.ToList().IndexOf(name) + 1;
            device.ItemsSource = names.Prepend(defaultName != null ? L.F("По умолчанию ({0})", defaultName) : L.T("По умолчанию")).ToList();
            device.SelectedIndex = IndexOf(_player.PreferredDevice);
            previewDevice.ItemsSource = names.Prepend(L.T("Как основной выход")).ToList();
            previewDevice.SelectedIndex = IndexOf(_player.PreviewDevice);
            reading.IsVisible = !_player.DevicesKnown;
            FillMainPairs();
            FillPreviewPairs();
            FillShown();
        });
        Fill();
        _refillOutput = Fill;
        pairs.SelectionChanged += (_, _) => { if (!_updating && pairs.SelectedIndex >= 0 && pairs.SelectedIndex != _player.ChannelPair) _player.ChannelPair = pairs.SelectedIndex; };
        previewPairs.SelectionChanged += (_, _) => { if (!_updating && previewPairs.SelectedIndex >= 0) _player.PreviewPair = previewPairs.SelectedIndex; };
        return new StackPanel
        {
            Children =
            {
                Section(L.T("Вывод звука"), L.T("Наушники, звуковая карта, Bluetooth, HDMI. Если выбранное устройство отключить, звук пойдёт на системное, а при подключении вернётся на выбранное. То же меню — значок рядом с громкостью."),
                    Row(L.T("Устройство"), device), PairsRow(pairs), reading),
                Section(L.T("Предпрослушка"), L.T("Куда звучит прослушка с меток в окне «Границы и метки». Другая звуковая карта или другие каналы — основной трек играет дальше. Тот же выход — на время прослушки основной трек встаёт на паузу."),
                    Row(L.T("Устройство"), previewDevice), PairsRow(previewPairs)),
                Section(L.T("Какие выходы показывать"), L.T("Снимите галочку с выхода, который не нужен (например, HDMI): его не будет в списках, и случайно его не выбрать. Выбранный сейчас выход убрать нельзя. При «По умолчанию» выход назначает Windows, поэтому на мероприятии лучше выбрать карту здесь самому."),
                    shown),
            },
        };
    }

    /// <summary>Строка «Каналы» видна, только когда у устройства больше двух выходов.</summary>
    private static Control PairsRow(ComboBox pairs)
    {
        var row = Row(L.T("Каналы"), pairs);
        row.IsVisible = pairs.IsVisible;
        pairs.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) row.IsVisible = pairs.IsVisible; };
        return row;
    }

    /// <summary>ReplayGain (раньше — в окне «Эквалайзер и громкость»): режим, предусиление, треки без тегов, расчёт.</summary>
    private Control BuildReplayGain()
    {
        var rg = _player.ReplayGain;
        var mode = new ComboBox { ItemsSource = new[] { L.T("Выключено"), L.T("По треку"), L.T("По альбому") }, SelectedIndex = (int)rg.Mode, MinWidth = 180 };
        var preamp = new Slider { Minimum = -12, Maximum = 12, Width = 220, TickFrequency = 0.5, IsSnapToTickEnabled = true, Value = rg.Preamp };
        var untagged = new Slider { Minimum = -12, Maximum = 6, Width = 220, TickFrequency = 0.5, IsSnapToTickEnabled = true, Value = rg.UntaggedGain };
        var preampValue = new TextBlock { Width = 60, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
        var untaggedValue = new TextBlock { Width = 60, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
        var protect = new ToggleSwitch { OnContent = "", OffContent = "", IsChecked = rg.PreventsClipping };
        var stats = Note("");
        var calculate = Action(L.T("Рассчитать для треков без значений"), () => { });
        string Db(double v) => Math.Abs(v) < 0.05 ? L.T("0 дБ") : v.ToString("+0.0;-0.0", L.Culture) + L.T(" дБ");
        void Show()
        {
            preampValue.Text = Db(preamp.Value);
            untaggedValue.Text = Db(untagged.Value);
            preamp.IsEnabled = untagged.IsEnabled = protect.IsEnabled = mode.SelectedIndex > 0;
        }
        void Changed()
        {
            Show();
            if (_updating) return;
            _player.ReplayGain = new ReplayGainSettings
            {
                Mode = (ReplayGainMode)Math.Max(0, mode.SelectedIndex), Preamp = preamp.Value, UntaggedGain = untagged.Value,
                PreventsClipping = protect.IsChecked == true,
            };
        }
        mode.SelectionChanged += (_, _) => Changed();
        preamp.ValueChanged += (_, _) => Changed();
        untagged.ValueChanged += (_, _) => Changed();
        protect.IsCheckedChanged += (_, _) => Changed();
        async Task UpdateStats() => stats.Text = await _owner.LoudnessStatsFromSettingsAsync();
        calculate.Click += async (_, _) =>
        {
            calculate.IsEnabled = false;
            await _owner.CalculateLoudnessAsync(new Progress<string>(text => stats.Text = text));
            calculate.IsEnabled = true;
            await UpdateStats();
        };
        Show();
        _ = UpdateStats();
        return Section(L.T("ReplayGain"),
            L.T("Громкость берётся из тегов ReplayGain файлов. Для треков без тегов её можно рассчитать: плеер измерит громкость (EBU R128, эталон −18 LUFS) и сохранит результат в медиатеке. Файлы не меняются, теги из файлов важнее рассчитанных. Пока ReplayGain включён, «Выравнивать громкость треков» в автосведении не используется."),
            Row(L.T("Режим"), mode),
            Row(L.T("Предусиление"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { preamp, preampValue } }),
            Row(L.T("Для треков без тегов"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { untagged, untaggedValue } }),
            Row(L.T("Не допускать перегрузки (по пику трека)"), protect),
            new StackPanel { Spacing = 6, Children = { calculate, stats } });
    }

    // ── Контроллер ───────────────────────────────────────────────────────────

    /// <summary>Готовая раскладка Pioneer DDJ-XP2 (как таблица «Что делают кнопки» на Mac).</summary>
    internal static readonly (string Control, string Action)[] XP2Layout =
    [
        ("HOT CUE, верхний ряд", "назад, играть/пауза, играть/пауза, вперёд"),
        ("HOT CUE, второй ряд", "Beat Jump: назад, шаг меньше, шаг больше, вперёд; SHIFT + пэд — сохранённые петли 1–4"),
        ("HOT CUE, два нижних ряда", "метки 1–8: пустой пэд — поставить, занятый — перейти; SHIFT + пэд — удалить"),
        ("FX LEVEL", "громкость"),
        ("BEAT JUMP", "прыжок назад / вперёд на 1, 2, 4, 8 долей (нижний ряд — 4, 8, 16, 32)"),
        ("SHIFT + BEAT JUMP", "петля на ¼ … 32 доли"),
        ("4 BEAT", "петля на 4 доли / выход из петли"),
        ("½ и ×2", "половина и двойная длина петли; с SHIFT — начало и конец петли"),
        ("SYNC", "Автосведение вкл/выкл"),
        ("QUANTIZE", "метки точно на долю"),
        ("MUTE", "без звука"),
        ("Энкодер и LOAD", "ход по списку треков; нажатие или LOAD — играть выбранный"),
    ];

    private Control BuildController()
    {
        var page = new StackPanel();
        var status = new TextBlock { Text = _owner.ControllerStatus, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };
        StatusTick += () => status.Text = _owner.ControllerStatus;
        page.Children.Add(Section(L.T("DJ-контроллер (экспериментально)"),
            L.T("Поддержка контроллеров экспериментальная. У Pioneer DDJ-XP2 — готовая раскладка; у любого MIDI-контроллера кнопки и ручки можно назначить самому. Драйвер не нужен: плеер находит контроллер сам, в том числе подключённый на ходу."),
            Toggle(L.T("Подключать MIDI-контроллеры"), _owner.ControllerEnabled, v => { _owner.SetControllerEnabled(v); status.Text = _owner.ControllerStatus; }),
            status,
            Row(L.T("Свои назначения"), Action(L.T("Свои назначения MIDI…"), _owner.OpenMidiMapping))));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,16,*") };
        for (var r = 0; r < XP2Layout.Length; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var (control, action) = XP2Layout[r];
            var c = new TextBlock { Text = L.T(control), Margin = new Thickness(0, 5), VerticalAlignment = VerticalAlignment.Top };
            var a = new TextBlock { Text = L.T(action), Margin = new Thickness(0, 5), Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right };
            Grid.SetRow(c, r); Grid.SetRow(a, r); Grid.SetColumn(a, 2);
            grid.Children.Add(c); grid.Children.Add(a);
        }
        page.Children.Add(Section(L.T("Что делают кнопки"), L.T("Пэды горят цветами меток, включённые функции подсвечиваются."), grid));
        return page;
    }

    // ── Медиатека ────────────────────────────────────────────────────────────

    private Control BuildLibrary()
    {
        var page = new StackPanel();
        var dynamic = new StackPanel();
        page.Children.Add(dynamic);
        async Task Refresh()
        {
            var s = await _owner.LibrarySummaryAsync();
            dynamic.Children.Clear();
            BuildLibrarySections(dynamic, s, () => _ = Refresh());
        }
        _ = Refresh();
        var ui = UiSettings.Load();
        page.Children.Add(Section(L.T("Резервные копии"), null, _owner.CreateBackupsPanel(this)));
        // «Проверка» — постоянные переключатели (не зависят от чтения базы).
        page.Children.Insert(1, Section(L.T("Проверка"),
            L.T("Проверка находит новые и изменённые файлы, а перемещённые и переименованные переносит, сохраняя избранное, историю и плейлисты. Если файл пропал, трек помечается и остаётся в медиатеке, пока вы не удалите его."),
            Toggle(L.T("Проверять папки при запуске"), ui.RescanOnLaunch, v => Save(x => x with { RescanOnLaunch = v })),
            Toggle(L.T("Названия и исполнители из имени файла"), Core.Models.TrackNaming.UsesFileName, v => _ = _owner.SetTitlesFromFileNameAsync(v),
                L.T("Для файлов вида «Исполнитель - Название.mp3», если теги пустые или неверные. Номер, BPM и тональность в начале имени («101 - 7B - …») отбрасываются. Теги в файлах не меняются.")),
            Toggle(L.T("Следить за папками (новые файлы появляются сразу)"), ui.WatchFolders, _owner.SetWatchFolders)));
        return page;
    }

    private void BuildLibrarySections(StackPanel host, MainWindow.LibrarySummary s, Action refresh)
    {
        var folders = new StackPanel { Spacing = 8 };
        if (s.Folders.Count == 0) folders.Children.Add(Note(L.T("Папки не добавлены")));
        foreach (var (id, path, tracks) in s.Folders)
        {
            var name = Path.GetFileName(path.TrimEnd('/', '\\')) is { Length: > 0 } n ? n : path;
            var check = Action(L.T("Проверить"), () => _ = _owner.RescanFromSettingsAsync([id]));
            var remove = Action(L.T("Убрать…"), async () => { await _owner.RemoveFolderFromSettingsAsync(id, name); refresh(); });
            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { new TextBlock { Text = L.F("Треков: {0}", tracks), Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center }, check, remove } };
            var row = new DockPanel();
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(right);
            row.Children.Add(new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = name, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = path, FontSize = 11, Foreground = Brushes.Gray, TextTrimming = TextTrimming.PrefixCharacterEllipsis },
                },
            });
            folders.Children.Add(row);
        }
        var add = Action(L.T("Добавить папку…"), () => { _owner.AddFolderFromSettings(); });
        var all = Action(L.T("Проверить все папки"), () => _ = _owner.RescanFromSettingsAsync(null));
        host.Children.Add(Section(L.T("Папки медиатеки"), null, folders,
            new DockPanel { LastChildFill = false, Children = { add.Docked(Dock.Left), all.Docked(Dock.Right) } }));

        var exclusions = new StackPanel { Spacing = 8 };
        foreach (var path in s.Excluded)
        {
            var back = Action(L.T("Снять"), async () => { await _owner.RemoveExclusionFromSettingsAsync(path); refresh(); });
            var row = new DockPanel();
            DockPanel.SetDock(back, Dock.Right);
            row.Children.Add(back);
            row.Children.Add(new TextBlock { Text = path, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.PrefixCharacterEllipsis });
            exclusions.Children.Add(row);
        }
        exclusions.Children.Add(Action(L.T("Исключить папку…"), async () => { await _owner.ExcludeFolderFromSettingsAsync(this); refresh(); }));
        host.Children.Add(Section(L.T("Исключения"), L.T("Подпапки, которые не попадают в медиатеку: например, сэмплы, черновики или архив."), exclusions));

        var removeMissing = Action(L.T("Удалить из медиатеки…"), async () => { await _owner.RemoveMissingFromSettingsAsync(); refresh(); });
        removeMissing.IsEnabled = s.Missing > 0;
        var restoreHidden = Action(L.T("Вернуть…"), async () => { await _owner.ShowHiddenTracksAsync(); refresh(); });
        restoreHidden.IsEnabled = s.Hidden > 0;
        var reveal = Action(OperatingSystem.IsWindows() ? L.T("Показать в Проводнике") : L.T("Показать в Finder"), () => MainWindow.RevealPath(s.DatabasePath));
        var dbPath = new TextBlock { Text = s.DatabasePath, FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };
        host.Children.Add(Section(L.T("База данных"), L.T("Медиатека — один файл: в нём треки, плейлисты, история, метки и настройки. Музыкальные файлы лежат на своих местах."),
            Row(L.T("Треков в медиатеке"), new TextBlock { Text = s.Tracks.ToString("N0", L.Culture) }),
            Row(L.T("Плейлистов"), new TextBlock { Text = s.Playlists.ToString("N0", L.Culture) }),
            Row(L.F("Файлы не найдены: {0}", s.Missing), removeMissing),
            Row(L.F("Убраны вручную: {0}", s.Hidden), restoreHidden),
            new StackPanel { Spacing = 4, Children = { Row(L.T("Файл"), reveal), dbPath } }));
    }
}

/// <summary>Мелочи раскладки для окна настроек.</summary>
internal static class SettingsLayout
{
    public static T Docked<T>(this T control, Dock dock) where T : Control
    {
        DockPanel.SetDock(control, dock);
        return control;
    }
}
