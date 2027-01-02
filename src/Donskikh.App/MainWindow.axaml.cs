using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.App;

/// <summary>
/// Главное окно: боковая панель (разделы медиатеки, папки), таблица треков, плеер, очередь.
/// Медиатека и панель — <c>MainWindow.Library.cs</c>, колонки — <c>MainWindow.Columns.cs</c>,
/// воспроизведение — <see cref="PlayerController"/> (общий для полного, среднего и мини-плеера).
/// </summary>
public partial class MainWindow : Window
{
    private const string ChannelUrl = "https://t.me/donskikh_music";

    private readonly StartupOptions _options;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private PlayerController? _player;
    private long? _artworkFor;
    private long? _selectedFor;
    private bool _closing;
    /// <summary>Медиатека и плеер уже открывались (Opened приходит при каждом показе окна).</summary>
    private bool _started;
    private bool _updatingVolume;
    private CompactPlayerWindow? _compact;

    public MainWindow() : this(new StartupOptions(null, false, null)) { }

    public MainWindow(StartupOptions options)
    {
        _options = options;
        InitializeComponent();
        if (options.UiTour != null) MoveToSpareScreen();
        // Копии треков CUE от прошлых переносов наружу (временные WAV) — старше суток убираются.
        _ = Task.Run(() => CueTrackExport.CleanOld());
        PlayerBar.SizeChanged += (_, e) => UpdatePlayerBarLayout(e.NewSize.Width);
        SetupColumns();
        SetupLibraryUi();
        SetupSearchScopes();
        SetupDragDrop();
        SetupGroups();

        _timer.Tick += (_, _) => UpdatePosition();
        _timer.Start();
        Waveform.SeekRequested += progress => _player?.Seek(progress);
        SetupWaveMenu();

        QueueList.ContextMenu = new ContextMenu();
        QueueList.ContextMenu.Opening += (_, _) => BuildQueueMenu(QueueList.ContextMenu);

        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        TrackHeldKeys(this);
        // Скачали в браузере и вернулись в плеер — файл уже в списке.
        Activated += (_, _) => { if (_source is TrackSource.Downloads) _ = _downloads?.RefreshAsync(); };
        Opened += async (_, _) =>
        {
            // Avalonia вызывает Opened при КАЖДОМ показе окна, не только при первом: возврат из среднего или мини-плеера
            // (Hide → Show) запускал всё заново — второй плеер и вторая медиатека в том же процессе, а первый плеер играл
            // дальше, и остановить его было нечем (отчёт тестера 15.12 на 0.19.1: звук после «Стоп» и закрытия,
            // «горячие клавиши заняты», «прошлый запуск завершился неожиданно»). Запуск — один раз.
            if (_started) { AppLog.Info("Главное окно снова показано"); return; }
            _started = true;
            // Окно дона — до медиатеки: пока ключа нет, нечего играть ни мышью, ни клавишами, ни MIDI (аудит 08.12).
            if (!await PassDonorGateAsync()) return;
            await OpenLibraryAsync();
            SetupUpdates();
            await RunStartupOptionsAsync();
        };
        Closing += OnClosingAskToQuit;
        Closing += (_, e) =>
        {
            if (e.Cancel) return;
            if (HoldCloseForTrash()) { e.Cancel = true; return; }
            SaveBeforeClose();
        };
        if (OperatingSystem.IsWindows()) Win32Properties.AddWndProcHookCallback(this, OnWindowsMessage);
        Closed += (_, _) =>
        {
            // Шаги отмечены: застрянет выход — в журнале видно, на чём (отчёт e3e198).
            _timer.Stop();
            using (UiSteps.Enter("Выход: MIDI")) StopController();
            using (UiSteps.Enter("Выход: горячие клавиши")) _hotkeys?.Dispose();
            using (UiSteps.Enter("Выход: системная панель")) _media?.Dispose();
            using (UiSteps.Enter("Выход: компактный плеер")) _compact?.Close();
            Func<Task>? cueTags;
            using (UiSteps.Enter("Выход: звук"))
            {
                cueTags = _player?.TakePendingTagWrites();
                _player?.Dispose();
            }
            using (UiSteps.Enter("Выход: сохранение")) FinishWork(cueTags);
            ExitGuard.Finish(this);
        };
    }

    /// <summary>Открытый средний или мини-плеер (для тестов).</summary>
    internal CompactPlayerWindow? CompactWindow => _compact;

    /// <summary>Плеер (создаётся после открытия медиатеки).</summary>
    internal PlayerController? Player => _player;

    private void CreatePlayer(string dataDirectory)
    {
        _player = new PlayerController(dataDirectory);
        _player.DevicesChanged += OnDevicesChanged;
        _player.Changed += OnPlayerChanged;
        _player.WaveformChanged += levels => { Waveform.Levels = levels; UpdateWaveMarks(); };
        _player.CuesChanged += () => Dispatcher.UIThread.Post(() => { UpdateWaveMarks(); InvalidateRowCues(); });
        _player.Message += Say;
        _player.PlayCounted += OnPlayCounted;
        SetupAutomixUi();
        SetupDJ();
        SetupMenuBar();
        _ = SetupHotkeysAsync();
    }

    private async Task RunStartupOptionsAsync()
    {
        // Ключи запуска и файлы из Проводника — только после подтверждения дона (аудит 08.12: файл, открытый двойным
        // щелчком, играл, пока висело окно ключа). Тихое обновление само проверяет доступ и подпись.
        if (!_options.UpdateNow) await _gatePassed.Task;
        await LoadCompactPrefsAsync(); // настройки среднего и мини-плеера (MainWindow.Compact.cs)
        if (_options.UpdateNow)
        {
            // Как «Скачать и установить» в окне обновления, только без вопросов и с тихим установщиком.
            var result = await Updates.CheckAsync(userInitiated: true);
            AppLog.Info($"Проверка обновления (облако): {result}");
            if (result is UpdateService.CheckResult.Available a)
            {
                try
                {
                    var setup = await Updates.DownloadAsync(a.Release);
                    UpdateService.RunInstaller(setup, silent: true);
                    AppLog.Info("Установщик обновления запущен");
                }
                catch (Exception ex) { AppLog.Error("Обновление не установлено", ex); }
            }
            Close();
            return;
        }
        if (_options.FillDemo is { } n) await FillDemoAsync(n);
        if (_options.UiTour is { } tour) { await RunUiTourAsync(tour); return; }
        if (_options.ImportFolder is { } folder) await ImportFolderAsync(folder);
        // Файлы, открытые из Проводника, и то, что успели передать следующие запуски, пока медиатека открывалась.
        var opened = _options.Paths.Concat(TakeHandedOffPaths()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (opened.Count > 0) await OpenPathsAsync(opened);
        if (_options.RecordPath is { } record)
        {
            // W6 (14.12): запуск записи выхода на виртуальной машине занимал до 10 с — не в потоке окна.
            var recorder = await Task.Run(() => new OutputRecorder(record));
            Closed += (_, _) => recorder.Dispose();
            await Task.Delay(500); // запись началась до звука
        }
        if (_options.AutomixMode is { } modeText && _player is { } ap &&
            Enum.TryParse<Core.Mixing.AutomixMode>(modeText.Split(':')[0], ignoreCase: true, out var mode))
        {
            var bars = modeText.Split(':') is [_, var b] && int.TryParse(b, out var nb) ? nb : ap.Automix.Bars;
            ap.Automix = ap.Automix with { IsEnabled = true, Mode = mode, CrossfadeSeconds = 3, Bars = bars };
            AppLog.Info($"Автосведение для проверки: {mode}, тактов {bars}");
        }
        if (_options.WaitAnalysis && _analysis != null)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await Task.Delay(300);
            while ((_analysis.IsRunning || _all.Any(t => !t.IsAnalyzed && t.AnalysisError == null)) && watch.Elapsed < TimeSpan.FromMinutes(3))
                await Task.Delay(250);
            await ReloadAsync();
            AppLog.Info($"Анализ перед проверкой: {watch.ElapsedMilliseconds} мс; " +
                        string.Join("; ", _all.Select(t => $"{t.Title}: BPM {t.MixBpm?.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) ?? "—"}, сетка {(t.IsAnalyzed ? "есть" : "нет")}")));
        }
        if (_options.RepeatAll && _player != null) _player.Repeat = Core.Player.RepeatMode.All;
        if (_options.Play && DisplayedRows() is { Count: > 0 } shown) PlayFromList(shown[0].Track);
        if (_options.SeekEnd is { } before && _player is { IsLoaded: true } p && p.Duration.TotalSeconds > before)
        {
            await Task.Delay(500);
            p.Seek((p.Duration.TotalSeconds - before) / p.Duration.TotalSeconds);
        }
        await RestorePlayerModeAsync(); // средний или мини-плеер, если программу закрыли в нём (MainWindow.Compact.cs)
        if (_options.ScreenshotPath != null || _options.RunSeconds != null)
        {
            await Task.Delay(TimeSpan.FromSeconds(_options.RunSeconds ?? 3));
            if (_options.ScreenshotPath is { } path) SaveScreenshot(path);
            AppLog.Info($"Проверка закончена: играет {(_player?.IsPlaying == true ? "да" : "нет")}, трек «{_player?.CurrentTrack?.Title}»");
            Close();
        }
    }

    /// <summary>Снимок окна в PNG (для проверок без человека).</summary>
    public void SaveScreenshot(string path)
    {
        var size = new Avalonia.PixelSize((int)Bounds.Width, (int)Bounds.Height);
        using var bitmap = new RenderTargetBitmap(size);
        bitmap.Render(this);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        bitmap.Save(path, new PngBitmapEncoderOptions());
    }

    // ── Воспроизведение ─────────────────────────────────────────────────────────

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<Button>(true) != null) return; // быстрые «слушать — стоп»
        if (TrackGrid.SelectedItem is TrackRow row) PlayFromList(row);
    }

    public bool IsPlaying => _player?.IsPlaying == true;
    public Track? CurrentTrack => _player?.CurrentTrack;

    /// <summary>Играть трек из таблицы: очередь — то, что сейчас видно в таблице, в том же порядке (как на Mac).</summary>
    public void PlayFromList(Track track) => PlayFromList(track, null);

    /// <summary>То же — с этой строки: трек бывает в плейлисте дважды, и дальше играет то, что стоит под ней (отчёт dd38bc).</summary>
    internal void PlayFromList(TrackRow row) => PlayFromList(row.Track, row);

    private void PlayFromList(Track track, TrackRow? row)
    {
        if (_player == null) return;
        if (track.IsMissing) { StatusText.Text = L.F("Файл не найден: {0}", track.FilePath); return; }
        var rows = DisplayedRows();
        var at = row == null ? -1 : rows.FindIndex(r => ReferenceEquals(r, row));
        if (at < 0 && row != null) at = rows.FindIndex(r => RowKey(r) == RowKey(row)); // список перечитан, строка прежняя
        if (at < 0) at = rows.FindIndex(r => r.Track.Id == track.Id);
        var (tracks, index) = at < 0 ? ([track], 0) : Core.Player.QueueFromList.Build(rows.Select(r => r.Track).ToList(), at);
        _player.PlayList(tracks, index, (_rowsSource as TrackSource.Playlist)?.PlaylistId); // чьи строки на экране, а не что уже выбрали
        LinkQueueToSource(tracks, at < 0 ? null : rows[at]);
    }

    private void UpdatePlayerBarLayout(double width)
    {
        var narrow = width < 1000;
        if (narrow && ReferenceEquals(PlayerWaveRow.Parent, TransportPanel))
        {
            TransportPanel.Children.Remove(PlayerWaveRow);
            Grid.SetRow(PlayerWaveRow, 1);
            Grid.SetColumnSpan(PlayerWaveRow, 3);
            PlayerBar.Children.Add(PlayerWaveRow);
        }
        else if (!narrow && ReferenceEquals(PlayerWaveRow.Parent, PlayerBar))
        {
            PlayerBar.Children.Remove(PlayerWaveRow);
            TransportPanel.Children.Add(PlayerWaveRow);
        }
        LevelMeter.IsVisible = !narrow;
        // В узком окне волна — отдельной строкой, и кнопкам хватает своей ширины: остальное — названию трека.
        TransportButtons.Spacing = narrow ? 0 : 6;
        PlayerBar.ColumnDefinitions[1].Width = narrow ? GridLength.Auto : new GridLength(2.5, GridUnitType.Star);
        // В узком окне — без «Макс.»: панель не должна превращаться в кашу (отзыв тестера 10.12); «Без звука» остаётся.
        MaxVolumeButton.IsVisible = !narrow;
        VolumeSlider.Width = narrow ? 64 : 100;
    }

    private void OnStop(object? sender, RoutedEventArgs e) => _player?.Stop();

    private void OnStopAfterTrack(object? sender, RoutedEventArgs e)
    {
        if (_player is { } player) player.StopAfterTrack = !player.StopAfterTrack;
    }

    private void OnFade(object? sender, RoutedEventArgs e)
    {
        _player?.ToggleFade();
        ShowFading(); // не играет — фейда нет, а кнопка уже нажалась
    }

    private void ShowFading() => FadeButton.IsChecked = _player?.IsFading == true;

    private void OnPlayerChanged()
    {
        if (_player == null) return;
        var track = _player.CurrentTrack;
        NowTitle.Text = track?.Title ?? L.T("Ничего не играет");
        NowArtist.Text = track?.DisplayArtist ?? "";
        ArtworkFrame.Background = ArtworkPlaceholder.Brush(Donskikh.Core.Library.ArtworkSeed.For(track));
        NowInfo.Text = track == null ? "" : string.Join(" · ", new[]
        {
            track.MixBpm is > 0 ? $"{track.BpmText} BPM" : null,
            track.DisplayKey.Length > 0 ? track.DisplayKey : null,
            track.Format,
        }.Where(s => s != null));
        PlayIcon.Data = (Avalonia.Media.Geometry)this.FindResource(_player.IsPlaying ? "IconPause" : "IconPlay")!;
        ShuffleButton.IsChecked = _player.Shuffle;
        RepeatButton.IsChecked = _player.Repeat != RepeatMode.Off;
        StopAfterButton.IsChecked = _player.StopAfterTrack;
        ShowFading();
        RepeatIcon.Data = (Avalonia.Media.Geometry)this.FindResource(_player.Repeat == RepeatMode.One ? "IconRepeatOne" : "IconRepeat")!;
        ToolTip.SetTip(RepeatButton, _player.Repeat.Title());
        _updatingVolume = true;
        VolumeSlider.Value = _player.Volume;
        _updatingVolume = false;
        Waveform.Levels = _player.CurrentWaveform;
        UpdateWaveMarks();

        if (track != null && _artworkFor != track.Id)
        {
            _artworkFor = track.Id;
            _ = LoadArtworkAsync(track);
        }
        // Новый трек — выделить и показать его строку (если он есть в таблице).
        if (track != null && _selectedFor != track.Id)
        {
            _selectedFor = track.Id;
            if (PlayingRow(track.Id) is { } shown)
            {
                TrackGrid.SelectedItem = shown;
                ScrollToPlaying(shown); // «Играющий трек в списке» (Настройки → Основные)
            }
        }
        RefreshRowClasses();
        MarkPlayingPlaylist();
        RefreshQueue();
        _compact?.Refresh();
        UpdateMediaControls();
    }

    private async Task LoadArtworkAsync(Track track)
    {
        ArtworkImage.Source = null;
        _artworkBytes = null;
        var bytes = await Task.Run(() => Core.Library.ArtworkReader.Read(track.AudioPath));
        if (_player?.CurrentTrack?.Id != track.Id) return;
        _artworkBytes = bytes;
        UpdateMediaControls(force: true);
        if (bytes == null) return;
        try
        {
            using var stream = new MemoryStream(bytes);
            var bitmap = Bitmap.DecodeToWidth(stream, 128);
            ArtworkImage.Source = bitmap;
            _compact?.SetArtwork(bitmap);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Обложка не читается ({track.FilePath}): {ex.Message}");
        }
    }

    internal Bitmap? CurrentArtwork => ArtworkImage.Source as Bitmap;

    private void OnPlayPause(object? sender, RoutedEventArgs e) => TogglePlayPause();

    private DateTime _lastToggle = DateTime.MinValue;

    /// <summary>
    /// Играть/пауза; <paramref name="origin"/> — откуда команда (в журнал). Повтор с клавиатуры, горячих клавиш и
    /// контроллера быстрее 0,25 с не переключает туда-обратно (Mac 1.1.13: двойное срабатывание медиаклавиш).
    /// </summary>
    public bool TogglePlayPause(string origin = "кнопка", bool debounce = false)
    {
        if (_player == null) return false;
        var now = DateTime.UtcNow;
        if (debounce && now - _lastToggle < TimeSpan.FromSeconds(0.25))
        {
            AppLog.Info($"Играть/пауза ({origin}): повтор быстрее 0,25 с — пропущен");
            return false;
        }
        _lastToggle = now;
        AppLog.Info($"Играть/пауза: {origin}");
        if (!_player.IsLoaded && _player.QueueIndex == null)
        {
            var first = TrackGrid.SelectedItem as TrackRow ?? DisplayedRows().FirstOrDefault();
            if (first != null) PlayFromList(first);
            return true;
        }
        _player.TogglePlayPause();
        return true;
    }

    private void OnNext(object? sender, RoutedEventArgs e) => _player?.Next();
    private void OnPrevious(object? sender, RoutedEventArgs e) => _player?.Previous();

    private void OnShuffle(object? sender, RoutedEventArgs e)
    {
        if (_player != null) _player.Shuffle = !_player.Shuffle;
    }

    private void OnRepeat(object? sender, RoutedEventArgs e)
    {
        if (_player != null) _player.Repeat = _player.Repeat.Next();
    }

    private void OnVolumeChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_player != null && !_updatingVolume) _player.Volume = (float)e.NewValue;
        UpdateMuteButton(e.NewValue);
    }

    /// <summary>Кнопка у ползунка (как на Mac): без звука — динамик с чертой и «Вернуть звук».</summary>
    private void UpdateMuteButton(double volume)
    {
        if (MuteButton == null || MuteIcon == null) return;
        var muted = volume <= 0;
        MuteIcon.Data = (Avalonia.Media.Geometry?)Application.Current?.FindResource(muted ? "IconMute" : "IconVolume");
        ToolTip.SetTip(MuteButton, muted ? L.T("Вернуть звук") : L.T("Без звука"));
    }

    /// <summary>«Без звука» у ползунка — тот же переключатель, что сочетание и меню: повтор возвращает прежнюю громкость.</summary>
    private void OnMuteClick(object? sender, RoutedEventArgs e) => PerformHotkey(HotkeyAction.Mute);

    private void OnMaxVolumeClick(object? sender, RoutedEventArgs e) => VolumeSlider.Value = 1;

    private void OnBalanceChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_player == null) return;
        var v = Math.Abs(e.NewValue) < 0.06 ? 0 : e.NewValue; // к центру «прилипает»
        _player.Balance = (float)v;
    }

    private Avalonia.Controls.Primitives.PopupFlyoutBase? _soundFlyout;

    /// <summary>Окно звука: устройства перечитываются при каждом открытии (подключили наушники — они уже в списке).</summary>
    private void OnSoundFlyoutOpening(object? sender, EventArgs e)
    {
        if (_player == null) return;
        _soundFlyout = sender as Avalonia.Controls.Primitives.PopupFlyoutBase;
        BalanceSlider.Value = _player.Balance;
        BuildDeviceList();
    }

    /// <summary>Список устройств пришёл (или выбранное не открылось), когда окно звука уже открыто.</summary>
    private void OnDevicesChanged()
    {
        if (_soundFlyout is { IsOpen: true }) BuildDeviceList();
    }

    internal void BuildDeviceList()
    {
        using var uiStep = UiSteps.Enter("Список звуковых устройств");
        if (_player == null) return;
        DeviceList.Children.Clear();
        var devices = _player.Devices();
        var names = _player.DeviceNames();
        var preferred = _player.PreferredDevice;
        var current = _player.OutputDeviceName;
        void Add(string title, string? name, bool selected)
        {
            var item = new RadioButton { Content = title, IsChecked = selected, GroupName = "device" };
            item.IsCheckedChanged += (_, _) =>
            {
                if (item.IsChecked == true && _player.PreferredDevice != name) _player.PreferredDevice = name;
            };
            DeviceList.Children.Add(item);
        }
        var defaultName = devices.FirstOrDefault(d => d.IsDefault).Name;
        Add(defaultName != null ? L.F("По умолчанию ({0})", defaultName) : L.T("По умолчанию"), null, preferred == null);
        foreach (var name in names) Add(name, name, preferred == name);
        if (devices.Count == 0)
            DeviceList.Children.Add(new TextBlock { Text = _player.DevicesKnown ? L.T("Устройства не найдены") : "…", Foreground = Avalonia.Media.Brushes.Gray });
        // Многоканальная карта (пульт, внешняя карта): пара каналов, в которую идёт звук — как на Mac.
        if (preferred != null && _player.ChannelsOf(preferred) is var channels && channels > 2)
        {
            var pairs = Enumerable.Range(0, channels / 2).Select(i => L.F("Каналы {0}–{1}", 2 * i + 1, 2 * i + 2)).ToList();
            var box = new ComboBox { ItemsSource = pairs, SelectedIndex = Math.Min(_player.ChannelPair, pairs.Count - 1), MinWidth = 160 };
            box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0 && box.SelectedIndex != _player.ChannelPair) _player.ChannelPair = box.SelectedIndex; };
            DeviceList.Children.Add(new TextBlock { Text = L.T("Выход"), Foreground = Avalonia.Media.Brushes.Gray, Margin = new Avalonia.Thickness(0, 6, 0, 0) });
            DeviceList.Children.Add(box);
        }
        // Предпрослушка (Mac 1.1.14): отдельная карта или пара каналов — основной трек играет дальше.
        var previewNames = new List<string> { L.T("Как основной выход") };
        previewNames.AddRange(names);
        var previewBox = new ComboBox { ItemsSource = previewNames, MinWidth = 240,
            SelectedIndex = _player.PreviewDevice is { } pd ? Math.Max(0, previewNames.IndexOf(pd, 1)) : 0 };
        var previewPairs = new ComboBox { MinWidth = 160 };
        void FillPreviewPairs()
        {
            var ch = _player.PreviewDevice is { } d ? _player.ChannelsOf(d) : 2;
            // Выбранная пара видна, даже если карта сейчас её не показывает: прослушка в неё откажет, и здесь её меняют.
            ch = Math.Max(ch, 2 * (_player.PreviewPair + 1));
            previewPairs.IsVisible = ch > 2;
            previewPairs.ItemsSource = Enumerable.Range(0, Math.Max(1, ch / 2)).Select(i => L.F("Каналы {0}–{1}", 2 * i + 1, 2 * i + 2)).ToList();
            previewPairs.SelectedIndex = Math.Min(_player.PreviewPair, Math.Max(0, ch / 2 - 1));
        }
        FillPreviewPairs();
        previewBox.SelectionChanged += (_, _) =>
        {
            _player.PreviewDevice = previewBox.SelectedIndex <= 0 ? null : previewNames[previewBox.SelectedIndex];
            FillPreviewPairs();
        };
        previewPairs.SelectionChanged += (_, _) => { if (previewPairs.SelectedIndex >= 0) _player.PreviewPair = previewPairs.SelectedIndex; };
        DeviceList.Children.Add(new TextBlock { Text = L.T("Предпрослушка"), Foreground = Avalonia.Media.Brushes.Gray, Margin = new Avalonia.Thickness(0, 8, 0, 0) });
        DeviceList.Children.Add(previewBox);
        DeviceList.Children.Add(previewPairs);
        // Пока карта открывается, звук ещё на прежней — «не подключено» было бы неправдой.
        if (preferred != null && current != null && current != preferred && !_player.IsOutputBusy)
            DeviceList.Children.Add(new TextBlock
            {
                Text = L.F("«{0}» сейчас не подключено — звук идёт в «{1}». Подключите — звук вернётся сам.", preferred, current),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 11, Foreground = Avalonia.Media.Brushes.Gray,
            });
    }

    private bool _frameLoop;

    /// <summary>
    /// Нужны ли кадры экрана: курсор проходит полточки быстрее, чем тикает таймер окна (короткий трек, широкое окно). Обычному
    /// треку хватает таймера, а цикл кадров будил окно 60 раз в секунду зря.
    /// </summary>
    internal bool NeedsFrames(TimeSpan duration) =>
        duration > TimeSpan.Zero && duration.TotalSeconds * 0.5 / Math.Max(1, WaveformView.Pixels(Waveform)) < _timer.Interval.TotalSeconds;

    /// <summary>Курсор на волне — каждый кадр экрана, пока играет (Mac 1.1.14: без рывков таймера и отставания).</summary>
    internal void EnsureFrameLoop()
    {
        if (_frameLoop || _player is not { IsPlaying: true } || !NeedsFrames(_player.Duration)) return;
        _frameLoop = true;
        RequestAnimationFrame(OnFrame);
    }

    /// <summary>Время прошлого показанного кадра; null — ещё не было (не MinValue: вычитание из него переполняется).</summary>
    private TimeSpan? _lastFrame;

    /// <summary>Курсор — не чаще 30 раз в секунду (Mac 1.1.14): на экране 120 Гц чаще не видно, а процессор греется.</summary>
    internal void OnFrame(TimeSpan time)
    {
        try
        {
            if (_player is not { IsPlaying: true, IsLoaded: true } p || !IsVisible || !NeedsFrames(p.Duration)) { _frameLoop = false; return; }
            if (_lastFrame is not { } last || time < last || time - last >= TimeSpan.FromMilliseconds(32))
            {
                _lastFrame = time;
                var dur = p.Duration.TotalSeconds;
                if (!Waveform.IsDragging && dur > 0) Waveform.MoveCursor(p.LivePosition.TotalSeconds / dur);
            }
            RequestAnimationFrame(OnFrame);
        }
        catch (Exception ex)
        {
            // Цикл кадров не должен «зависнуть включённым»: тогда курсор стоит до перезапуска.
            _frameLoop = false;
            AppLog.Error("Кадр курсора", ex);
        }
    }

    /// <summary>Идёт ли цикл кадров курсора (для проверок).</summary>
    internal bool FrameLoopRunning => _frameLoop;

    private void UpdatePosition()
    {
        if (_player is not { IsLoaded: true } p)
        {
            Waveform.Incoming = null;
            _taskbar.Update(ShownWindow, false, false, default, default);
            if (_player != null) UpdateLevelMeter();
            return;
        }
        EnsureFrameLoop();
        var pos = p.IsPlaying ? p.LivePosition : p.Position;
        var dur = p.Duration;
        if (!Waveform.IsDragging && !_frameLoop) Waveform.MoveCursor(dur.TotalSeconds > 0 ? pos.TotalSeconds / dur.TotalSeconds : 0);
        ElapsedText.Text = Format(pos);
        RemainingText.Text = "-" + Format(dur - pos);
        var playing = p.IsPlaying;
        if (_wasPlaying != playing) { _wasPlaying = playing; OnPlayerChanged(); }
        var incoming = p.Incoming;
        Waveform.Incoming = incoming;
        _compact?.UpdatePosition(pos, dur, incoming);
        _taskbar.Update(ShownWindow, true, playing, pos, dur);
        UpdateLevelMeter();
    }

    private bool _wasPlaying;
    private readonly TaskbarProgress _taskbar = new();
    private Window ShownWindow => _compact is { } compact ? compact : this;

    internal static string Format(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }

    // ── Очередь ───────────────────────────────────────────────────────────────

    private void OnToggleQueue(object? sender, RoutedEventArgs e)
    {
        QueuePanel.IsVisible = !QueuePanel.IsVisible;
        QueueButton.IsChecked = QueuePanel.IsVisible;
        RefreshQueue();
    }

    private void RefreshQueue()
    {
        if (_player == null || !QueuePanel.IsVisible) return;
        var items = new List<QueueItem>();
        if (_player.QueueIndex is { } current && current < _player.QueueTracks.Count)
            items.Add(new QueueItem(current, _player.QueueTracks[current], IsCurrent: true));
        // Порядок «как прозвучит» (с перемешиванием); индекс — место в очереди.
        var tracks = _player.QueueTracks;
        var used = new HashSet<int>(items.Select(i => i.Index));
        foreach (var t in _player.UpNext(200))
        {
            var index = Enumerable.Range(0, tracks.Count).FirstOrDefault(i => !used.Contains(i) && tracks[i].Id == t.Id, -1);
            if (index < 0) continue;
            used.Add(index);
            items.Add(new QueueItem(index, t, IsCurrent: false));
        }
        QueueList.ItemsSource = items;
        // Сводка — по всей очереди, а не по показанным 200 (отзыв 0.19.6: «200 треков», а в очереди 473).
        var shown = items.Count(i => !i.IsCurrent);
        double seconds = 0;
        var total = 0;
        foreach (var t in _player.UpNext(int.MaxValue)) { total++; seconds += t.Duration; }
        QueueInfo.Text = total == 0 ? L.T("Очередь пуста")
            : $"{Plural(total, "трек", "трека", "треков")} · {Format(TimeSpan.FromSeconds(seconds))}"
              + (shown < total ? " · " + L.F("показаны первые {0}", shown) : "");
    }

    private void OnQueueDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (QueueList.SelectedItem is QueueItem item) _player?.PlayQueueIndex(item.Index);
    }

    private void OnClearQueue(object? sender, RoutedEventArgs e) => _player?.ClearUpNext();

    private void BuildQueueMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        var selected = QueueList.SelectedItems?.OfType<QueueItem>().Where(i => !i.IsCurrent).ToList() ?? [];
        if (QueueList.SelectedItem is QueueItem first)
            AddItem(menu, L.T("Играть"), () => _player?.PlayQueueIndex(first.Index));
        AddItem(menu, selected.Count > 1 ? L.F("Убрать из очереди ({0})", selected.Count) : L.T("Убрать из очереди"),
            () => _player?.RemoveFromQueue(selected.Select(i => i.Index).ToList()), enabled: selected.Count > 0);
        AddItem(menu, L.T("Очистить очередь"), () => _player?.ClearUpNext());
        AddItem(menu, L.T("Выстроить очередь для сведения"), () => _ = ArrangeQueueAsync(), enabled: _player?.CanArrangeQueue == true);
        menu.Items.Add(QueueSortMenu(selected.Select(i => i.Index).ToList()));
        AddQueueToolsItems(menu);
    }

    /// <summary>Метки и петли звучащего трека — на волну в панели плеера (как на Mac).</summary>
    private void UpdateWaveMarks()
    {
        if (_player == null) return;
        var (markers, loops) = WaveMarks.For(_player);
        Waveform.Markers = markers;
        Waveform.Loops = loops;
    }

    private void OnToggleCuePads(object? sender, RoutedEventArgs e) => ShowCuePads(CuePadsHost.Child == null);

    // ── Режимы окна ───────────────────────────────────────────────────────────

    private void OnMediumPlayer(object? sender, RoutedEventArgs e) => ShowCompact(CompactMode.Medium);
    private void OnMiniPlayer(object? sender, RoutedEventArgs e) => ShowCompact(CompactMode.Mini);

    /// <summary>Средний или мини-плеер: главное окно прячется, компактное показывается (как на Mac).</summary>
    internal void ShowCompact(CompactMode mode)
    {
        if (_player == null) return;
        HoldOwnedWindows(this);
        if (_compact is { } old)
        {
            HoldOwnedWindows(old);
            old.ReturnToFull = false; // сочетанием клавиш средний ↔ мини: главное окно между ними не мелькает
            old.Close();
        }
        _compact = new CompactPlayerWindow(this, _player, mode);
        AttachMenuShortcuts(_compact);
        _compact.Closed += (_, _) =>
        {
            if (_compact?.ReturnToFull == true && !_closing) ShowFull();
            _compact = null;
        };
        _compact.Show();
        Hide();
        ReturnOwnedWindows(_compact);
        _ = _library?.Run(r => r.SetSetting("win.playerMode", mode == CompactMode.Mini ? "mini" : "medium"));
    }

    /// <summary>Вернуться к полному плееру.</summary>
    internal void ShowFull()
    {
        Show();
        ReturnOwnedWindows(this);
        Activate();
        _ = _library?.Run(r => r.SetSetting("win.playerMode", "full"));
    }

    private readonly List<(Window Window, PixelPoint At)> _heldWindows = [];

    /// <summary>
    /// Окно плеера сейчас спрячется или закроется, а с ним Windows спрячет «Настройки», эквалайзер и другие открытые окна
    /// (отчёт 6ec836). Отцепить их и показать снова над новым видом плеера — с тем же содержимым.
    /// </summary>
    internal void HoldOwnedWindows(Window from)
    {
        foreach (var w in from.OwnedWindows.Where(w => w is { IsVisible: true, IsDialog: false } && w is not CompactPlayerWindow).ToList())
        {
            _heldWindows.Add((w, w.Position));
            w.Hide();
        }
    }

    private void ReturnOwnedWindows(Window to)
    {
        var held = _heldWindows.ToList();
        _heldWindows.Clear();
        foreach (var (w, at) in held)
        {
            // Остаётся там, куда его поставили, а не прыгает в центр нового вида.
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Position = at;
            w.Show(to);
        }
    }

    /// <summary>
    /// Esc в поле поиска (как поле поиска на Mac): текст есть — поиск снимается, фокус уходит в список;
    /// поле уже пустое — просто фокус в список. Средний плеер делает так же (<c>CompactPlaylistPanel</c>).
    /// </summary>
    internal bool HandleSearchEscape(object? source)
    {
        if (source is not Visual visual || !(ReferenceEquals(visual, SearchBox) || SearchBox.IsVisualAncestorOf(visual))) return false;
        if (!string.IsNullOrEmpty(SearchBox.Text)) SearchBox.Text = "";
        TrackGrid.Focus();
        return true;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
        {
            SearchBox.Focus();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F1) { OpenHelp(); e.Handled = true; return; }
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && (HandleSearchEscape(e.Source) || HandlePreviewEscape(e.Source))) { e.Handled = true; return; }
        if (e.Source is TextBox) return;
        if (HandleWindowHotkey(e)) { e.Handled = true; return; } // назначенное пользователем важнее встроенного
        if (HandleCueKeys(e)) { e.Handled = true; return; }
        if (HandleClipboardKeys(e)) { e.Handled = true; return; }
        switch (e.Key)
        {
            case Key.C when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt):
                ShowCuePads(CuePadsHost.Child == null);
                e.Handled = true;
                break;
            case Key.A when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt):
                ToggleAutomix();
                e.Handled = true;
                break;
            case Key.Space:
                TogglePlayPause("пробел", debounce: true);
                e.Handled = true;
                break;
            case Key.Delete or Key.Back when e.KeyModifiers == KeyModifiers.None && DeleteSelection(e.Source as Visual):
                e.Handled = true;
                break;
            case Key.Enter when TrackGrid.SelectedItem is TrackRow row:
                PlayFromList(row);
                e.Handled = true;
                break;
            case Key.Right when e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta:
                _player?.Next();
                e.Handled = true;
                break;
            case Key.Left when e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta:
                _player?.Previous();
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Delete / Backspace, как на Mac: в обычном плейлисте выбранные строки сразу убираются из плейлиста, в медиатеке
    /// (и в умном плейлисте) — «Убрать из медиатеки?» с подтверждением, в очереди — убираются из очереди. Работает,
    /// только когда фокус в этом списке. Возвращает true, если клавиша обработана.
    /// </summary>
    internal bool DeleteSelection(Visual? source)
    {
        if (source == null) return false;
        if (source == QueueList || source.FindAncestorOfType<ListBox>(includeSelf: true) == QueueList)
        {
            var queued = QueueList.SelectedItems?.OfType<QueueItem>().Where(i => !i.IsCurrent).Select(i => i.Index).ToList() ?? [];
            if (queued.Count == 0) return false;
            _player?.RemoveFromQueue(queued);
            return true;
        }
        if (source != TrackGrid && source.FindAncestorOfType<DataGrid>(includeSelf: true) != TrackGrid) return false;
        var rows = TrackGrid.SelectedItems.OfType<TrackRow>().ToList();
        if (rows.Count == 0) return false;
        if (_source is TrackSource.Playlist(var playlistId) && _playlists.FirstOrDefault(p => p.Id == playlistId) is { IsSmart: false })
        {
            var entries = rows.Where(r => r.EntryId != null).Select(r => r.EntryId!.Value).ToList();
            if (entries.Count == 0) return false;
            AppLog.Info($"Delete: убрано из плейлиста {entries.Count}");
            _ = ChangePlaylistsAsync(r => r.RemovePlaylistEntries(entries));
            return true;
        }
        _ = RemoveTracksAsync(rows.Select(r => r.Track).DistinctBy(t => t.Id).ToList());
        return true;
    }

    private async void OnAbout(object? sender, RoutedEventArgs e)
    {
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "";
        var open = await MessageWindow.Show(this, L.T("О программе"),
            L.F("DONSKIKH Media Player для Windows\nВерсия {0}\n\nКанал автора: t.me/donskikh_music", version) + "\n\n" +
                L.T("Если плеер оказался полезен, вы можете поддержать его развитие добровольным донатом.") + "\n" +
                (Donor.IsConfirmed ? L.T("Вы — дон сообщества") : L.T("Обновления плеера — для донов сообщества.")),
            primary: L.T("Открыть канал"), secondary: L.T("Закрыть"));
        if (open) await Launcher.LaunchUriAsync(new Uri(ChannelUrl));
    }
}
