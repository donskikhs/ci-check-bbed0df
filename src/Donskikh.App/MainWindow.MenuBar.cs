using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.App;

/// <summary>
/// Строка меню окна (0.23.0, как меню Mac-версии в <c>SonoraApp.swift</c>): Файл, Правка, Вид, Управление, Медиатека,
/// Справка. Ctrl вместо ⌘, Ctrl+Alt вместо ⌥⌘. Пункты прежних «Меню ▾» и «DJ ▾» разнесены сюда: DJ-синхронизация —
/// «Файл → Синхронизировать», выгрузка — «Медиатека → Экспорт», «Настройки…» — «Файл».
/// Сочетания работают и без открытого меню: одна таблица команд (<see cref="MenuCommand"/>) даёт и подписи в меню,
/// и обработку клавиш. Клавиши, которые окно знало раньше (пробел, Ctrl+C/X/V, Delete, 1–8, I/O/L, [ ], −/=,
/// Ctrl+Alt+A, Ctrl+Alt+C, Ctrl+←/→, Ctrl+F, Ctrl+,, F1), обрабатываются по-старому: этот обработчик стоит после них.
/// </summary>
public partial class MainWindow
{
    /// <summary>Команда меню: заголовок, сочетание (и запасные), действие, доступность и галочка.</summary>
    /// <param name="InText">Сочетание работает и когда фокус в поле ввода (Ctrl+N, Ctrl+O…; стрелки и буквы — нет).</param>
    /// <param name="InCompact">Сочетание работает и в среднем / мини-плеере (режимы окна, звук, эквалайзер).</param>
    internal sealed record MenuCommand(string Id, Func<string> Header, KeyGesture? Gesture, Action Run,
        Func<bool>? IsEnabled = null, Func<bool>? IsChecked = null, bool InText = false, bool InCompact = false,
        IReadOnlyList<KeyGesture>? Extra = null);

    private readonly Dictionary<string, MenuCommand> _commands = [];
    private Menu? _menuBar;

    /// <summary>Строка меню (для тестов и обхода окна).</summary>
    internal Menu? MenuBar => _menuBar;

    internal IReadOnlyDictionary<string, MenuCommand> MenuCommands => _commands;

    /// <summary>Выбранный пункт боковой панели (для тестов Ctrl+1…7 и Ctrl+Tab).</summary>
    internal string SelectedSidebarKey => _selectedKey;

    private static KeyGesture G(Key key, KeyModifiers modifiers = KeyModifiers.None) => new(key, modifiers);

    private const KeyModifiers Ctrl = KeyModifiers.Control, CtrlShift = KeyModifiers.Control | KeyModifiers.Shift,
        CtrlAlt = KeyModifiers.Control | KeyModifiers.Alt, CtrlAltShift = KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift;

    private void SetupMenuBar()
    {
        SetupSettingsShortcut();
        DefineCommands();
        _menuBar = new Menu();
        foreach (var (title, build) in TopMenus())
        {
            // «_» — буква для Alt (Alt+Ф — «Файл»), как в обычных программах Windows.
            var top = new MenuItem { Header = "_" + title };
            build(top.Items);
            var name = title;
            // Тестер 09.12: «Меню не открывается» — открытие и закрытие каждого меню пишутся в журнал.
            top.SubmenuOpened += (_, e) =>
            {
                if (!ReferenceEquals(e.Source, top)) return;
                top.Items.Clear();
                build(top.Items);
                AppLog.Info($"Меню «{name}»: открыто, пунктов {top.Items.OfType<MenuItem>().Count()}");
            };
            top.PropertyChanged += (_, e) =>
            {
                if (e.Property == MenuItem.IsSubMenuOpenProperty && e.NewValue is false) AppLog.Info($"Меню «{name}»: закрыто");
            };
            _menuBar.Items.Add(top);
        }
        MenuBarHost.Child = _menuBar;
        if (AddFolderButton.Flyout is MenuFlyout add)
        {
            LogMenu(add, "+");
            foreach (var item in add.Items.OfType<MenuItem>()) ShowGestureText(item);
        }
        AddHandler(KeyDownEvent, OnMenuShortcutKey, RoutingStrategies.Tunnel);
    }

    /// <summary>Сочетания меню в среднем и мини-плеере (там свои клавиши, поэтому только команды с <c>InCompact</c>).</summary>
    internal void AttachMenuShortcuts(Window window) =>
        window.AddHandler(KeyDownEvent, (_, e) => HandleMenuShortcut(e, compact: true), RoutingStrategies.Tunnel);

    private void OnMenuShortcutKey(object? sender, KeyEventArgs e) => HandleMenuShortcut(e, compact: false);

    /// <summary>Выполнить команду по сочетанию; true — нашлась и выполнена.</summary>
    internal bool HandleMenuShortcut(KeyEventArgs e, bool compact)
    {
        if (e.Handled || _player == null || !GateOpen) return false;
        var inText = e.Source is TextBox;
        foreach (var command in _commands.Values)
        {
            if (command.Id == "exit") continue; // Alt+F4 закрывает окно сама Windows — здесь только подпись
            if (compact && !command.InCompact) continue;
            if (inText && !command.InText) continue;
            if (!Matches(command, e)) continue;
            if (command.IsEnabled?.Invoke() == false) return false;
            e.Handled = true;
            Execute(command, "клавиша");
            return true;
        }
        return false;
    }

    private static bool Matches(MenuCommand command, KeyEventArgs e)
    {
        if (command.Gesture?.Matches(e) == true) return true;
        return command.Extra?.Any(g => g.Matches(e)) == true;
    }

    private static void Execute(MenuCommand command, string origin)
    {
        AppLog.Info($"Меню ({origin}): «{command.Header()}»");
        try { command.Run(); }
        catch (Exception ex) { AppLog.Error($"Команда «{command.Id}» не выполнена", ex); }
    }

    /// <summary>Выполнить команду меню по её имени (для тестов и обхода окна).</summary>
    internal bool RunMenuCommand(string id)
    {
        if (!_commands.TryGetValue(id, out var command) || command.IsEnabled?.Invoke() == false) return false;
        Execute(command, "вызов");
        return true;
    }

    // ── Пункты ───────────────────────────────────────────────────────────────

    private MenuItem Item(string id)
    {
        var command = _commands[id];
        var item = new MenuItem
        {
            Header = command.Header(),
            InputGesture = command.Gesture,
            IsEnabled = command.IsEnabled?.Invoke() ?? true,
            Tag = id,
        };
        if (command.IsChecked is { } check)
        {
            item.ToggleType = MenuItemToggleType.CheckBox;
            item.IsChecked = check();
        }
        item.Click += (_, _) => Execute(command, "меню");
        ShowGestureText(item);
        return item;
    }

    /// <summary>
    /// Подпись сочетания по-человечески: Avalonia пишет «Ctrl+OemComma» и «Ctrl+Alt+D1» — здесь «Ctrl+,», «Ctrl+Alt+1»,
    /// «Ctrl+↑» (текст в шаблоне пункта задаётся поверх привязки).
    /// </summary>
    internal static void ShowGestureText(MenuItem item) => item.TemplateApplied += (_, e) =>
    {
        if (item.InputGesture is { } gesture && e.NameScope.Find<TextBlock>("PART_InputGestureText") is { } text) text.Text = GestureText(gesture);
    };

    internal static string GestureText(KeyGesture gesture)
    {
        var parts = new List<string>();
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        parts.Add(gesture.Key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)(gesture.Key - Key.D0)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            >= Key.NumPad0 and <= Key.NumPad9 => ((int)(gesture.Key - Key.NumPad0)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemPlus => "=",
            Key.OemMinus => "−",
            Key.Space => L.T("Пробел"),
            Key.Up => "↑",
            Key.Down => "↓",
            Key.Left => "←",
            Key.Right => "→",
            Key.Delete => "Del",
            var key => key.ToString(),
        });
        return string.Join("+", parts);
    }

    private void Add(ItemCollection items, params string[] ids)
    {
        foreach (var id in ids) items.Add(id == "-" ? new Separator() : Item(id));
    }

    private static MenuItem Sub(string header, Action<ItemCollection> fill)
    {
        var sub = new MenuItem { Header = header };
        fill(sub.Items);
        return sub;
    }

    private IEnumerable<(string Title, Action<ItemCollection> Build)> TopMenus()
    {
        yield return (L.T("Файл"), items =>
        {
            Add(items, "newPlaylist", "newSmartPlaylist", "-", "addFiles", "addFolder", "-", "findTracks", "importPlaylist", "importCrates");
            items.Add(Sub(L.T("Синхронизировать"), sub => Add(sub, "syncSerato", "syncRekordbox", "syncVirtualDJ", "syncITunes", "syncTraktor")));
            Add(items, "exportPlaylist", "-", "settings", "-", "exit");
        });
        yield return (L.T("Правка"), items => Add(items, "cut", "copy", "paste", "selectAll", "-", "trash", "-", "find"));
        yield return (L.T("Вид"), items =>
        {
            Add(items, "sidebar", "-", "viewList", "viewAlbums", "selectionView", "waveColumn", "-", "modeFull", "modeMedium", "modeMini", "compactOnTop", "-", "nextPlaylist", "previousPlaylist", "-",
                "equalizer", "equalizerOn", "-", "cuePads");
        });
        yield return (L.T("Управление"), items =>
        {
            Add(items, "playPause", "stop", "fade", "-", "next", "previous", "seekForward", "seekBackward", "-",
                "volumeUp", "volumeDown", "mute", "-", "favorite", "-", "shuffle", "stopAfterTrack", "repeat", "-",
                "automix", "arrangeQueue", "arrangePlaylist", "-", "saveQueue", "clearQueue", "-", "quantizeCues", "writeCues");
            if (_player != null)
            {
                var controller = Sub(L.T("MIDI-контроллер"), _ => { });
                AddControllerMenu(controller.Items);
                items.Add(controller);
            }
        });
        yield return (L.T("Медиатека"), items =>
        {
            Add(items, "sectionLibrary", "sectionAll", "sectionRecent", "sectionFavorites", "sectionFolders", "sectionDuplicates",
                "sectionStatistics", "-", "rescan");
            var holder = new MenuItem();
            AddRemoveFoldersItems(holder, null);
            var removeItems = holder.Items.OfType<object>().ToList();
            holder.Items.Clear();
            foreach (var item in removeItems) items.Add(item);
            Add(items, "hiddenTracks", "-", "moveUp", "moveDown", "autoAnalyze", "analyzePending", "editCurrentTags");
            items.Add(Sub(L.T("Сортировка для сведения"), sub => Add(sub, "sortKeyUp", "sortKeyDown", "sortTempoUp", "sortTempoDown", "-", "sortNone")));
            items.Add(new Separator());
            items.Add(Sub(L.T("Экспорт"), sub => Add(sub, "exportRekordbox", "exportSerato")));
            AddTransferMenu(items);
        });
        yield return (L.T("Справка"), items =>
        {
            Add(items, "help", "-");
            AddUpdatesMenu(items);
            items.Add(new Separator());
            AddDonorMenu(items);
            Add(items, "authorChannel", "-", "about");
        });
    }

    // ── Команды ──────────────────────────────────────────────────────────────

    private void Define(string id, Func<string> header, KeyGesture? gesture, Action run, Func<bool>? enabled = null,
        Func<bool>? check = null, bool inText = false, bool inCompact = false, params KeyGesture[] extra) =>
        _commands[id] = new MenuCommand(id, header, gesture, run, enabled, check, inText, inCompact, extra.Length > 0 ? extra : null);

    private void Define(string id, string header, KeyGesture? gesture, Action run, Func<bool>? enabled = null,
        Func<bool>? check = null, bool inText = false, bool inCompact = false, params KeyGesture[] extra) =>
        Define(id, () => header, gesture, run, enabled, check, inText, inCompact, extra);

    private void DefineCommands()
    {
        _commands.Clear();
        var isPlaylist = () => _source is TrackSource.Playlist;
        var hasTrack = () => _player?.CurrentTrack != null;

        // Файл
        Define("newPlaylist", L.T("Новый плейлист…"), G(Key.N, Ctrl), () => _ = CreatePlaylistAsync(null, []), inText: true);
        Define("newSmartPlaylist", L.T("Новый умный плейлист…"), null, () => _ = CreateSmartAsync(null));
        Define("addFiles", L.T("Добавить файлы…"), G(Key.O, Ctrl), () => _ = AddFilesAsync(), inText: true);
        Define("addFolder", L.T("Добавить папку…"), G(Key.O, CtrlShift), () => OnAddFolder(null, new RoutedEventArgs()), inText: true);
        Define("findTracks", L.T("Найти треки…"), null, () => _ = ShowFindTracksAsync());
        Define("importPlaylist", L.T("Импортировать плейлист…"), null, () => _ = ImportPlaylistAsync());
        // Как «Файл → Импорт кретов Serato…» (⇧⌘I) на Mac; раньше — только в меню заголовка «Плейлисты».
        Define("importCrates", L.T("Импорт кретов Serato…"), G(Key.I, CtrlShift), () => _ = ImportSeratoCratesDialogAsync(), inText: true);
        Define("syncSerato", L.T("Синхронизировать с Serato…"), null, () => _ = SyncSeratoAsync());
        Define("syncRekordbox", L.T("Синхронизировать с rekordbox…"), null, () => _ = SyncRekordboxAsync());
        Define("syncVirtualDJ", L.T("Синхронизировать с VirtualDJ…"), null, () => _ = SyncVirtualDJAsync());
        Define("syncITunes", L.T("Синхронизировать с iTunes…"), null, () => _ = SyncITunesAsync());
        Define("syncTraktor", L.T("Синхронизировать с Traktor…"), null, () => _ = SyncTraktorAsync());
        Define("exportPlaylist", L.T("Экспортировать плейлист…"), G(Key.E, CtrlShift), ExportCurrentPlaylist, isPlaylist, inText: true);
        Define("settings", L.T("Настройки…"), SettingsGesture, OpenSettings, inText: true, inCompact: true);
        Define("exit", L.T("Выход"), G(Key.F4, KeyModifiers.Alt), Close);

        // Правка (Ctrl+C/X/V и Ctrl+F — старые клавиши окна, здесь только подписи и щелчок)
        var hasRows = () => TrackGrid.SelectedItems.Count > 0;
        Define("cut", L.T("Вырезать"), G(Key.X, Ctrl), () => _ = CutSelectionAsync(), hasRows);
        Define("copy", L.T("Копировать"), G(Key.C, Ctrl), () => _ = CopySelectionAsync(), hasRows);
        Define("paste", L.T("Вставить"), G(Key.V, Ctrl), () => _ = PasteAsync());
        Define("selectAll", L.T("Выделить все треки"), G(Key.A, Ctrl), () => { TrackGrid.SelectAll(); TrackGrid.Focus(); });
        // Без сочетания клавиш — решение автора: в Корзину только из меню (Mac 1.1.17).
        Define("trash", L.T("Переместить в Корзину…"), null, () => _ = MoveToTrashAsync(SelectedTracks()), hasRows);
        Define("find", L.T("Найти"), G(Key.F, Ctrl), () => SearchBox.Focus());

        // Вид
        Define("modeFull", L.T("Полный плеер"), G(Key.D1, CtrlAlt), () => SwitchPlayerMode(null),
            check: () => _compact == null, inCompact: true, extra: G(Key.NumPad1, CtrlAlt));
        Define("modeMedium", L.T("Средний плеер"), G(Key.D2, CtrlAlt), () => SwitchPlayerMode(CompactMode.Medium),
            check: () => _compact?.Mode == CompactMode.Medium, inCompact: true, extra: G(Key.NumPad2, CtrlAlt));
        Define("modeMini", L.T("Мини-плеер"), G(Key.D3, CtrlAlt), () => SwitchPlayerMode(CompactMode.Mini),
            check: () => _compact?.Mode == CompactMode.Mini, inCompact: true, extra: G(Key.NumPad3, CtrlAlt));
        Define("compactOnTop", L.T("Компактный плеер поверх всех окон"), null, ToggleCompactOnTop,
            check: () => CompactPrefs.MediumOnTop && CompactPrefs.MiniOnTop);
        Define("nextPlaylist", L.T("Следующий плейлист"), G(Key.Tab, Ctrl), () => StepPlaylist(1), () => _playlists.Count > 0, inText: true);
        Define("previousPlaylist", L.T("Предыдущий плейлист"), G(Key.Tab, CtrlShift), () => StepPlaylist(-1), () => _playlists.Count > 0, inText: true);
        Define("equalizer", L.T("Эквалайзер…"), G(Key.E, CtrlAlt), OpenEqualizer, inCompact: true);
        Define("equalizerOn", L.T("Эквалайзер включён"), null,
            () => { if (_player is { } p) p.Equalizer = p.Equalizer with { IsEnabled = !p.Equalizer.IsEnabled }; },
            check: () => _player?.Equalizer.IsEnabled == true);
        Define("cuePads", L.T("Метки и петли"), G(Key.C, CtrlAlt), () => ShowCuePads(CuePadsHost.Child == null), check: () => _cuePads != null);

        // Управление
        Define("playPause", () => _player?.IsPlaying == true ? L.T("Пауза") : L.T("Воспроизвести"), G(Key.Space),
            () => TogglePlayPause("меню"));
        Define("stop", L.T("Остановить"), G(Key.OemPeriod, Ctrl), () => _player?.Stop(), inCompact: true);
        Define("next", L.T("Следующий трек"), G(Key.Right, Ctrl), () => _player?.Next(), inCompact: true);
        Define("previous", L.T("Предыдущий трек"), G(Key.Left, Ctrl), () => _player?.Previous(), inCompact: true);
        Define("seekForward", L.T("Вперёд на 10 секунд"), G(Key.Right, CtrlShift), () => _player?.SeekBy(10), hasTrack, inCompact: true);
        Define("seekBackward", L.T("Назад на 10 секунд"), G(Key.Left, CtrlShift), () => _player?.SeekBy(-10), hasTrack, inCompact: true);
        Define("volumeUp", L.T("Громче"), G(Key.Up, Ctrl), () => PerformHotkey(HotkeyAction.VolumeUp), inCompact: true);
        Define("volumeDown", L.T("Тише"), G(Key.Down, Ctrl), () => PerformHotkey(HotkeyAction.VolumeDown), inCompact: true);
        Define("mute", () => _player?.Volume == 0 ? L.T("Вернуть звук") : L.T("Без звука"), null, () => PerformHotkey(HotkeyAction.Mute));
        Define("favorite", () => _player?.CurrentTrack?.IsFavorite == true ? L.T("Убрать из избранного") : L.T("Добавить в избранное"),
            G(Key.L, Ctrl), () => PerformHotkey(HotkeyAction.ToggleFavorite), hasTrack, inCompact: true);
        Define("shuffle", L.T("Перемешивание"), null, () => PerformHotkey(HotkeyAction.ToggleShuffle), check: () => _player?.Shuffle == true);
        Define("stopAfterTrack", L.T("Не переходить к следующему треку"), null,
            () => { if (_player is { } p) p.StopAfterTrack = !p.StopAfterTrack; }, check: () => _player?.StopAfterTrack == true);
        Define("repeat", () => (_player?.Repeat ?? RepeatMode.Off).Title(), null, () => PerformHotkey(HotkeyAction.CycleRepeat));
        Define("automix", L.T("Автосведение"), G(Key.A, CtrlAlt), ToggleAutomix, check: () => _player?.Automix.IsEnabled == true);
        Define("fade", () => _player?.IsFading == true ? L.T("Отменить фейд") : L.T("Фейд: плавно остановить"), null,
            () => PerformHotkey(HotkeyAction.Fade), () => _player?.IsPlaying == true, inCompact: true);
        Define("arrangeQueue", L.T("Выстроить очередь для сведения"), null, () => _ = ArrangeQueueAsync(), () => _player?.CanArrangeQueue == true);
        Define("arrangePlaylist", L.T("Выстроить плейлист для сведения"), null, () => { if (OpenPlaylist is { } p) _ = ArrangePlaylistAsync(p.Id); },
            () => OpenPlaylist is { } p && CanArrangePlaylist(p.Id));
        Define("saveQueue", L.T("Сохранить очередь как плейлист…"), G(Key.S, CtrlShift), () => _ = SaveQueueAsPlaylistFromMenuAsync(),
            () => _player?.QueueTracks.Count > 0, inText: true);
        Define("clearQueue", L.T("Очистить очередь"), null, () => _player?.ClearUpNext());
        Define("quantizeCues", L.T("Привязывать метки к долям"), null,
            () => { if (_player is { } p) p.SetQuantizeCues(!p.QuantizeCues); }, check: () => _player?.QuantizeCues == true);
        Define("writeCues", L.T("Записывать метки в теги файлов (Serato, MP3/FLAC)"), null,
            () => { if (_player is { } p) p.SetWriteCuesToTags(!p.WriteCuesToTags); }, check: () => _player?.WriteCuesToTags == true);

        Define("sidebar", L.T("Боковая панель"), G(Key.S, CtrlAlt), ToggleSidebar, check: () => SidebarPanel.IsVisible);
        Define("viewList", L.T("Список"), null, () => OnViewList(null, new RoutedEventArgs()), check: () => _source is not TrackSource.Albums && !SelectionViewOn);
        Define("selectionView", L.T("Отбор"), null, () =>
        {
            var on = !SelectionViewOn;
            if (on && _source is TrackSource.Albums or TrackSource.Overview) SelectLibrarySection("all");
            SetSelectionView(on);
        }, check: () => SelectionViewOn);
        Define("waveColumn", L.T("Волна и метки в списке"), null, () => SetWaveColumn(!WaveColumnOn), check: () => WaveColumnOn);
        Define("viewAlbums", L.T("Альбомы"), null, ShowAlbumsView, check: () => _source is TrackSource.Albums);

        // Медиатека: разделы Ctrl+1…7 (как ⌘1…⌘7 на Mac)
        Define("sectionLibrary", () => SectionTitle("overview", L.T("Обзор")), G(Key.D1, Ctrl), () => SelectLibrarySection("overview"));
        Define("sectionAll", L.T("Все треки"), G(Key.D2, Ctrl), () => SelectLibrarySection("all"));
        Define("sectionRecent", L.T("Недавно добавленные"), G(Key.D3, Ctrl), () => SelectLibrarySection("recentAdded"));
        Define("sectionFavorites", L.T("Избранное"), G(Key.D4, Ctrl), () => SelectLibrarySection("favorites"));
        Define("sectionFolders", L.T("Все папки"), G(Key.D5, Ctrl), () => SelectLibrarySection("folders"));
        Define("sectionDuplicates", L.T("Дубликаты"), G(Key.D6, Ctrl), () => SelectLibrarySection("duplicates"));
        Define("sectionStatistics", L.T("Статистика"), G(Key.D7, Ctrl), () => SelectLibrarySection("statistics"));
        Define("autoAnalyze", L.T("Анализировать библиотеку"), null, () => SetAutoAnalyze(!_autoAnalyze), check: () => _autoAnalyze);
        Define("rescan", L.T("Проверить папки"), G(Key.R, Ctrl), () => _ = RescanAsync(null, L.T("меню")), inText: true, extra: G(Key.F5));
        Define("hiddenTracks", L.T("Убраны вручную…"), null, () => _ = ShowHiddenTracksAsync());
        Define("moveUp", L.T("Переместить выбранное выше"), G(Key.Up, CtrlAlt), () => _ = MoveSelectedAsync(-1));
        Define("moveDown", L.T("Переместить выбранное ниже"), G(Key.Down, CtrlAlt), () => _ = MoveSelectedAsync(1));
        Define("analyzePending", L.T("Анализировать BPM и тональность"), null, () => _analysis?.AnalyzePending(), () => _analysis != null);
        Define("editCurrentTags", L.T("Изменить теги текущего трека…"), G(Key.I, Ctrl),
            () => { if (_player?.CurrentTrack is { IsMissing: false } t) _ = EditTagsAsync([t]); }, hasTrack);
        Define("sortKeyUp", L.T("Тональность + BPM ↑"), G(Key.K, CtrlAlt), () => SetSortPreset(1));
        Define("sortKeyDown", L.T("Тональность + BPM ↓"), G(Key.K, CtrlAltShift), () => SetSortPreset(2));
        Define("sortTempoUp", L.T("BPM + тональность ↑"), G(Key.B, CtrlAlt), () => SetSortPreset(3));
        Define("sortTempoDown", L.T("BPM + тональность ↓"), G(Key.B, CtrlAltShift), () => SetSortPreset(4));
        Define("sortNone", L.T("Без сортировки"), null, () => SetSortPreset(0));
        Define("exportRekordbox", L.T("Экспорт для rekordbox…"), null, () => _ = ExportRekordboxAsync());
        Define("exportSerato", L.T("Экспорт в Serato DJ…"), null, () => _ = ExportSeratoAsync());

        // Справка
        Define("reportProblem", L.T("Отчёт о проблеме…"), G(Key.F12, CtrlShift),
            () => OpenReport(idea: false, afterCrash: false), inText: true, inCompact: true);
        Define("help", L.T("Справка DONSKIKH Media Player"), G(Key.F1), OpenHelp, inText: true);
        Define("authorChannel", L.T("Telegram-канал автора"), null, () => _ = Launcher.LaunchUriAsync(new Uri(AuthorChannel.Url)));
        Define("about", L.T("О программе"), null, () => OnAbout(null, new RoutedEventArgs()));
    }

    // ── Действия, которых раньше не было ─────────────────────────────────────

    private void OnSettingsButton(object? sender, RoutedEventArgs e) => OpenSettings();

    private void OnAddFilesMenu(object? sender, RoutedEventArgs e) => _ = AddFilesAsync();

    /// <summary>Ctrl+O — «Добавить файлы…» (как ⌘O на Mac): файлы в медиатеку; открыт обычный плейлист — и в него.</summary>
    private async Task AddFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Добавить файлы…"),
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(L.T("Музыка")) { Patterns = AudioFormats.Extensions.Select(e => "*" + e).ToList() }],
        });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count == 0) return;
        var ids = await ImportDroppedAsync(paths);
        if (ids.Count > 0 && _source is TrackSource.Playlist(var open) && !IsSmartPlaylist(open)) await AddToPlaylistAsync(open, ids);
    }

    private void ExportCurrentPlaylist()
    {
        if (_source is TrackSource.Playlist(var id) && _playlists.FirstOrDefault(p => p.Id == id) is { } playlist)
            _ = ExportM3UAsync(playlist.Id, playlist.Name);
    }

    /// <summary>Ctrl+Shift+S — «Сохранить очередь как плейлист…» (⇧⌘S на Mac): вся очередь в новый плейлист.</summary>
    private async Task SaveQueueAsPlaylistFromMenuAsync()
    {
        if (_player is not { QueueTracks.Count: > 0 } p) return;
        await CreatePlaylistAsync(null, p.QueueTracks.Select(t => t.Id).ToList());
    }

    /// <summary>Режим окна: null — полный плеер; иначе средний или мини (как ⌥⌘1/2/3 на Mac).</summary>
    internal void SwitchPlayerMode(CompactMode? mode)
    {
        if (mode is { } m)
        {
            if (_compact?.Mode != m) ShowCompact(m); else _compact.Activate();
            return;
        }
        if (_compact is { } compact) compact.Close();
        ShowFull();
    }

    private void ToggleCompactOnTop()
    {
        var on = !(CompactPrefs.MediumOnTop && CompactPrefs.MiniOnTop);
        CompactPrefs = CompactPrefs with { MediumOnTop = on, MiniOnTop = on };
        _compact?.ReapplyPrefs();
    }

    private string SectionTitle(string key, string fallback) =>
        LibraryList.ItemsSource is IEnumerable<SidebarNode> nodes && nodes.FirstOrDefault(n => n.Key == key) is { } node ? node.Title : fallback;

    /// <summary>
    /// Ctrl+1…7 — разделы медиатеки. «Все папки» — строка в разделе «Папки», «Статистика» — страница.
    /// </summary>
    internal void SelectLibrarySection(string key)
    {
        if (LibraryList.ItemsSource is IEnumerable<SidebarNode> nodes && nodes.FirstOrDefault(n => n.Key == key) is { } node)
        {
            LibraryList.SelectedItem = node;
            return;
        }
        switch (key)
        {
            case "statistics": OpenStatistics(); break;
            case "folders" when AllFoldersList.ItemsSource is IEnumerable<SidebarNode> folders && folders.FirstOrDefault(n => n.Source is Core.Models.TrackSource.AllFolders) is { } first:
                AllFoldersList.SelectedItem = first;
                break;
        }
    }

    private void SetSortPreset(int index)
    {
        if (SortBox.ItemCount > index) SortBox.SelectedIndex = index;
    }

    // ── Ctrl+Tab — плейлисты по кругу ────────────────────────────────────────

    /// <summary>Плейлисты в порядке боковой панели: вложенные — сразу за родителем (как <c>playlistNavigationOrder</c> на Mac).</summary>
    internal IReadOnlyList<string> PlaylistNavigationOrder()
    {
        var result = new List<string>();
        void Walk(IEnumerable<SidebarNode> nodes)
        {
            foreach (var n in nodes)
            {
                result.Add(n.Key);
                Walk(n.Children);
            }
        }
        Walk((IEnumerable<SidebarNode>?)PlaylistTree.ItemsSource ?? []);
        return result;
    }

    /// <summary>Соседний пункт по кругу; текущего нет в списке — первый (вперёд) или последний (назад).</summary>
    internal static T? Adjacent<T>(IReadOnlyList<T> order, T? current, int step) where T : class
    {
        if (order.Count == 0) return null;
        var index = current == null ? -1 : order.ToList().IndexOf(current);
        if (index < 0) return step >= 0 ? order[0] : order[^1];
        var count = order.Count;
        return order[((index + step) % count + count) % count];
    }

    /// <summary>Ctrl+Tab / Ctrl+Shift+Tab — следующий / предыдущий плейлист; путь к вложенному раскрывается.</summary>
    internal void StepPlaylist(int step)
    {
        var order = PlaylistNavigationOrder();
        var current = _selectedKey.StartsWith("playlist:", StringComparison.Ordinal) ? _selectedKey : null;
        if (Adjacent(order, current, step) is not { } next) return;
        ExpandPathTo((IEnumerable<SidebarNode>?)PlaylistTree.ItemsSource ?? [], next);
        _ = SelectSidebarKeyAsync(next);
    }

    private static bool ExpandPathTo(IEnumerable<SidebarNode> nodes, string key)
    {
        foreach (var n in nodes)
        {
            if (n.Key == key) return true;
            if (!ExpandPathTo(n.Children, key)) continue;
            n.IsExpanded = true;
            return true;
        }
        return false;
    }

    // ── Ctrl+Alt+↑/↓ — переместить выбранное ────────────────────────────────

    /// <summary>
    /// «Переместить выбранное выше / ниже» (⌥⌘↑/↓ на Mac): строку обычного плейлиста (фокус в таблице, порядок
    /// «Как в разделе»), закреплённый пункт, плейлист среди соседей или папку медиатеки — смотря где фокус и выбор.
    /// </summary>
    private async Task MoveSelectedAsync(int delta)
    {
        var focused = FocusManager?.GetFocusedElement() as Visual;
        bool Inside(Control c) => focused != null && (ReferenceEquals(focused, c) || focused.GetVisualAncestors().Contains(c));
        if (Inside(TrackGrid) && _source is TrackSource.Playlist(var playlistId) && !IsSmartPlaylist(playlistId)
            && TrackGrid.SelectedItem is TrackRow { EntryId: not null } row)
        {
            if (!ShowsOwnOrder) { await ExplainReorderBlockAsync(ReorderBlock.Sorted); return; }
            await MoveEntryAsync(row, delta);
            return;
        }
        if (Inside(PinnedList) && PinnedList.SelectedItem is SidebarNode pin)
        {
            await MovePinAsync(pin.Key, delta);
            return;
        }
        if (_selectedKey.StartsWith("playlist:", StringComparison.Ordinal) && long.TryParse(_selectedKey["playlist:".Length..], out var pid)
            && _playlists.FirstOrDefault(p => p.Id == pid) is { } playlist)
        {
            var siblings = _playlists.Where(p => p.ParentId == playlist.ParentId).Select(p => p.Id).ToList();
            if (Swap(siblings, pid, delta)) await ChangePlaylistsAsync(r => r.ReorderPlaylists(siblings));
            return;
        }
        if (_selectedKey.StartsWith("folder:", StringComparison.Ordinal) && long.TryParse(_selectedKey["folder:".Length..], out var fid)
            && FolderTree.ItemsSource is IEnumerable<SidebarNode> folders)
        {
            var ids = folders.Select(f => long.TryParse(f.Key["folder:".Length..], out var id) ? id : -1).Where(id => id >= 0).ToList();
            if (Swap(ids, fid, delta)) await ChangePlaylistsAsync(r => r.ReorderFolders(ids));
        }
    }

    /// <summary>Поменять элемент с соседом; false — двигать некуда.</summary>
    internal static bool Swap(List<long> ids, long id, int delta)
    {
        var i = ids.IndexOf(id);
        var j = i + Math.Sign(delta);
        if (i < 0 || j < 0 || j >= ids.Count) return false;
        (ids[i], ids[j]) = (ids[j], ids[i]);
        return true;
    }
}
