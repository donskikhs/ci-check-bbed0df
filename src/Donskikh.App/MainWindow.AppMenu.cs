using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>Статистика, «Убраны вручную», справка, выход (пункты прежнего «Меню ▾» — теперь в строке меню, MainWindow.MenuBar.cs).</summary>
public partial class MainWindow
{


    /// <summary>
    /// Открытие и закрытие меню — в журнал (отчёт тестера 09.12: «Меню» не открывается; по журналу будет видно,
    /// нажималась ли кнопка, открылось ли меню и сколько в нём пунктов).
    /// </summary>
    internal static void LogMenu(MenuFlyout flyout, string name)
    {
        flyout.Opened += (_, _) => AppLog.Info($"{name}: открыто, пунктов {flyout.Items.Count}");
        flyout.Closed += (_, _) => AppLog.Info($"{name}: закрыто");
    }

    private async Task ChangeLanguageAsync(string code)
    {
        if (code == L.Current) return;
        (UiSettings.Load() with { Language = code }).Save();
        var name = L.All.First(l => l.Code == code).NativeName;
        if (await MessageWindow.Show(this, name, L.T("Новый язык будет применён после перезапуска плеера."),
                primary: L.T("Перезапустить сейчас"), secondary: L.T("Позже")))
        {
            AppLog.Info($"Перезапуск после смены языка ({code})");
            Restart();
        }
    }

    /// <summary>«Статистика» — страница в окне, как на Mac (пункт боковой панели).</summary>
    internal void OpenStatistics()
    {
        if (_compact != null) ShowFull();
        if (LibraryList.ItemsSource is IEnumerable<SidebarNode> nodes && nodes.FirstOrDefault(n => n.Key == "statistics") is { } node)
            LibraryList.SelectedItem = node;
    }

    internal StatisticsView? StatisticsPage => AltView.Content as StatisticsView;

    private StatisticsView BuildStatistics()
    {
        var library = _library!;
        return new StatisticsView(
            period => library.Run(r => Statistics.Make(r.Database, period)),
            ExportHistoryCsvAsync,
            async reset => await ProtectedChangeAsync(r => r.ClearHistory(reset)));
    }

    private async Task ExportHistoryCsvAsync(StatisticsPeriod period)
    {
        if (_library == null) return;
        var owner = WindowOwner.Visible(this);
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("Экспорт CSV…"), SuggestedFileName = $"DONSKIKH-history-{DateTime.Now:yyyy-MM-dd}.csv", DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        var rows = await _library.Run(r => Statistics.History(r.Database, period));
        await File.WriteAllTextAsync(path, Statistics.Csv(rows), new System.Text.UTF8Encoding(false));
        StatusText.Text = L.F("Сохранено: {0}", Path.GetFileName(path));
    }

    /// <summary>«Названия и исполнители из имени файла» — показ меняется сразу, теги не трогаются.</summary>
    internal async Task SetTitlesFromFileNameAsync(bool value)
    {
        Core.Models.TrackNaming.UsesFileName = value;
        (UiSettings.Load() with { TitlesFromFileName = value }).Save();
        await ReloadAsync();
    }

    /// <summary>«Убраны вручную» (Mac 1.1.14): треки, убранные из медиатеки, — вернуть выбранные или все.</summary>
    internal async Task ShowHiddenTracksAsync()
    {
        if (_library == null) return;
        var hidden = await _library.Run(r => r.HiddenTracks());
        var list = new ListBox { SelectionMode = SelectionMode.Multiple, Height = 320,
            ItemsSource = hidden.Select(h => h.Path).ToList() };
        var back = new Button { Content = L.T("Вернуть выбранные") };
        var all = new Button { Content = L.T("Вернуть все") };
        var close = new Button { Content = L.T("Закрыть"), IsDefault = true };
        var window = new Window
        {
            Title = L.T("Убраны вручную"), Width = 640, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Avalonia.Media.IBrush?)this.FindResource("Surface"),
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(18), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = hidden.Count == 0 ? L.T("Убранных вручную треков нет.")
                        : L.T("Эти файлы убраны из медиатеки вручную — проверка папок их не добавляет. Возвращённые появятся после проверки папок."),
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    list,
                    new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Children = { back, all, close } },
                },
            },
        };
        async Task Restore(IReadOnlyList<string> paths)
        {
            if (paths.Count == 0) return;
            var n = await _library!.Run(r => r.Unhide(paths));
            AppLog.Info($"Возвращено из убранных вручную: {n}");
            window.Close();
            await RescanAsync(null, L.T("вернуть убранные"));
        }
        back.Click += async (_, _) => await Restore(list.SelectedItems?.OfType<string>().ToList() ?? []);
        all.Click += async (_, _) => await Restore(hidden.Select(h => h.Path).ToList());
        close.Click += (_, _) => window.Close();
        back.IsEnabled = all.IsEnabled = hidden.Count > 0;
        await window.ShowDialog(WindowOwner.Visible(this));
    }

    private HelpWindow? _help;

    internal HelpWindow? HelpWindowInstance => _help;

    internal void OpenHelp()
    {
        if (_help != null) { _help.Activate(); return; }
        _help = new HelpWindow();
        _help.Closed += (_, _) => _help = null;
        _help.Show(WindowOwner.Visible(this));
    }

    private bool _quitConfirmed;

    /// <summary>Закрытие крестиком или Alt+F4 — вопрос «Закрыть DONSKIKH Media Player?» (как на Mac, с «Больше не спрашивать»).
    /// Программное закрытие (обновление, восстановление из копии, проверки) и выключение Windows — без вопроса.</summary>
    private async void OnClosingAskToQuit(object? sender, WindowClosingEventArgs e)
    {
        if (_quitConfirmed || e.IsProgrammatic || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown) return;
        if (e.CloseReason == WindowCloseReason.WindowClosing && _compact is { IsVisible: true } compact)
        {
            e.Cancel = true;
            HoldOwnedWindows(this);
            Hide();
            ReturnOwnedWindows(compact);
            compact.Activate();
            _ = _library?.Run(r => r.SetSetting(PlayerModeSettingKey, compact.Mode == CompactMode.Mini ? "mini" : "medium"));
            return;
        }
        if (!UiSettings.Load().ConfirmQuit) return;
        e.Cancel = true;
        var playing = _player?.IsPlaying == true;
        var (close, suppress) = await MessageWindow.ShowWithOption(this, L.T("Закрыть DONSKIKH Media Player?"),
            playing ? L.T("Музыка остановится.") : L.T("Медиатека и очередь сохранятся."),
            L.T("Больше не спрашивать"), L.T("Закрыть"), L.T("Отмена"));
        if (suppress) (UiSettings.Load() with { ConfirmQuit = false }).Save();
        if (!close) { AppLog.Info("Выход отменён"); return; }
        _quitConfirmed = true;
        Close();
    }
}
