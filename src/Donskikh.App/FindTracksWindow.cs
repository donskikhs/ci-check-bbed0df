using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Donskikh.Core;
using Donskikh.Core.ExternalPlaylists;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// «Файл → Найти треки…» — как <c>ExternalPlaylistImportSheet</c> на Mac: ссылка на открытый плейлист или трек Яндекс
/// Музыки, список «Исполнитель — Название» или CSV → такие же треки своей медиатеки → новый плейлист. Поиск — только по
/// медиатеке. Окно одно на оба входа, как на Mac.
/// </summary>
public sealed class FindTracksWindow : Window
{
    /// <param name="Label">«Исполнитель — Название · 6:21» — чтобы различить версии одного трека.</param>
    public sealed record Candidate(long Id, string Label);

    /// <summary>Строка итога: что искали, чем кончилось и треки медиатеки на выбор.</summary>
    public sealed record Row(int Number, ExternalTrack Item, ExternalMatch.Kind Result, IReadOnlyList<Candidate> Candidates);

    /// <summary>Что умеет хозяин окна (в тестах подменяется).</summary>
    /// <param name="Load">Прочитать плейлист по ссылке — единственный запрос в сеть, только по «Найти».</param>
    /// <param name="Match">Найти треки в медиатеке.</param>
    /// <param name="Create">Создать плейлист (название, id); true — получилось, окно закрывается.</param>
    /// <param name="Show">Показать треки в списке «Все треки».</param>
    public sealed record Services(
        Func<string, CancellationToken, Task<ExternalPlaylist>> Load,
        Func<ExternalPlaylist, CancellationToken, Task<IReadOnlyList<Row>>> Match,
        Func<string, IReadOnlyList<long>, Task<bool>> Create,
        Func<IReadOnlyList<long>, Task> Show);

    /// <summary>Файл списка больше — это не список (10 000 треков — около 1 МБ).</summary>
    internal const int MaxListFile = 5 * 1024 * 1024;

    private readonly Services _services;
    private readonly CancellationTokenSource _closed = new();
    private bool _busy;

    // Ввод
    internal readonly TextBox LinkBox = new() { PlaceholderText = "https://music.yandex.ru/playlists/…" };
    internal readonly TextBox ListBoxText = new()
    {
        AcceptsReturn = true, AcceptsTab = false, Height = 170, TextWrapping = TextWrapping.NoWrap, VerticalContentAlignment = VerticalAlignment.Top,
    };
    internal readonly Expander ListSection = new() { Header = L.T("Список треков или файл CSV"), HorizontalAlignment = HorizontalAlignment.Stretch };
    internal readonly TextBlock ErrorText = new() { Foreground = Brushes.OrangeRed, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    internal readonly Button FindButton = new() { Content = L.T("Найти"), IsDefault = true, IsEnabled = false, Classes = { "accent" } };
    private readonly Button _openFile = new() { Content = L.T("Открыть файл…") };
    private readonly StackPanel _progress = new() { Orientation = Orientation.Horizontal, Spacing = 10, IsVisible = false };
    private readonly Control _input;

    // Итог
    internal readonly TextBox NameBox = new();
    internal readonly TextBlock Summary = new();
    internal readonly ListBox Results = new();
    internal readonly Button CreateButton = new() { IsDefault = true, Classes = { "accent" } };
    internal readonly Button ShowButton = new() { Content = L.T("Показать в медиатеке") };
    internal readonly Button CopyButton = new() { Content = L.T("Скопировать ненайденные") };
    private readonly Button _save = new() { Content = L.T("Сохранить ненайденные…") };
    private readonly TextBlock _hint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Text = L.T("Похожие — другая версия или длительность. Выберите нужный трек или оставьте «Не добавлять».") };
    internal readonly TextBlock Incomplete = new() { FontSize = 12, Foreground = Brushes.Orange, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Control _output;
    private readonly IBrush? _secondary = (IBrush?)Application.Current?.FindResource("TextSecondary");

    private IReadOnlyList<Row> _rows = [];
    /// <summary>Номер строки → выбранный трек; нет записи — «Не добавлять».</summary>
    private readonly Dictionary<int, long> _choices = [];

    public FindTracksWindow(Services services)
    {
        _services = services;
        Title = L.T("Найти треки");
        Width = 700;
        MinWidth = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        _hint.Foreground = Summary.Foreground = _secondary;
        _input = BuildInput();
        _output = BuildOutput();
        ShowInput();
        Opened += (_, _) => LinkBox.Focus();
        Closed += (_, _) => _closed.Cancel();
    }

    internal IReadOnlyList<Row> Rows => _rows;
    internal bool ShowsResults => ReferenceEquals(Content, _output);

    /// <summary>Треки плейлиста по порядку: найденные и выбранные из похожих (один трек — один раз).</summary>
    internal IReadOnlyList<long> ChosenIds => _rows.Where(r => _choices.ContainsKey(r.Number)).Select(r => _choices[r.Number]).Distinct().ToList();

    /// <summary>Что в плейлист не попадёт — по одному в строке.</summary>
    internal string LeftOutText => string.Join(Environment.NewLine, _rows.Where(r => !_choices.ContainsKey(r.Number)).Select(r => r.Item.DisplayName));

    internal void Choose(int number, long? id)
    {
        if (id is { } value) _choices[number] = value; else _choices.Remove(number);
        UpdateChosen();
    }

    // ── Ввод ─────────────────────────────────────────────────────────────────

    private StackPanel BuildInput()
    {
        AutomationProperties.SetName(LinkBox, L.T("Ссылка на плейлист или трек Яндекс Музыки"));
        AutomationProperties.SetName(ListBoxText, L.T("Список треков"));
        LinkBox.TextChanged += (_, _) => UpdateCanFind();
        ListBoxText.TextChanged += (_, _) => UpdateCanFind();
        ListSection.PropertyChanged += (_, e) => { if (e.Property == Expander.IsExpandedProperty) UpdateCanFind(); };
        _openFile.Click += async (_, _) => await OpenListFileAsync();
        FindButton.Click += async (_, _) => await FindAsync();
        // Подсказка — над полем: в самом поле строки не переносятся, и длинный текст обрезался.
        var format = new TextBlock
        {
            FontSize = 12, Foreground = _secondary, TextWrapping = TextWrapping.Wrap,
            Text = L.T("По одному в строке: «Исполнитель — Название». Подойдёт и CSV, например выгрузка плейлиста Spotify."),
        };
        ListSection.Content = new StackPanel { Spacing = 8, Children = { format, ListBoxText, _openFile } };
        _progress.Children.Add(new ProgressBar { IsIndeterminate = true, Width = 120, MinWidth = 60, VerticalAlignment = VerticalAlignment.Center });
        _progress.Children.Add(new TextBlock { Text = L.T("Поиск…"), Foreground = _secondary, VerticalAlignment = VerticalAlignment.Center });
        var cancel = new Button { Content = L.T("Отмена"), IsCancel = true };
        cancel.Click += (_, _) => Close();
        return new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock { Text = L.T("Ссылка на плейлист или трек Яндекс Музыки") },
                LinkBox,
                new TextBlock
                {
                    FontSize = 12, Foreground = _secondary, TextWrapping = TextWrapping.Wrap,
                    Text = L.T("Треки ищутся в вашей медиатеке. По открытому плейлисту Яндекс Музыки или списку соберём плейлист из того, что есть."),
                },
                ListSection,
                ErrorText,
                Bar([_progress], [cancel, FindButton]),
            },
        };
    }

    private static DockPanel Bar(Control[] left, Control[] right)
    {
        static StackPanel Group(Control[] items)
        {
            var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            group.Children.AddRange(items);
            return group;
        }
        var end = Group(right);
        end.HorizontalAlignment = HorizontalAlignment.Right;
        return new DockPanel { Children = { Group(left), end } };
    }

    /// <summary>Свёрнутый список не участвует: что не видно, то и не ищется.</summary>
    private string ListText => ListSection.IsExpanded ? ListBoxText.Text?.Trim() ?? "" : "";
    private string LinkText => LinkBox.Text?.Trim() ?? "";

    private void UpdateCanFind() => FindButton.IsEnabled = !_busy && (LinkText.Length > 0 || ListText.Length > 0);

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _progress.IsVisible = busy;
        LinkBox.IsEnabled = ListBoxText.IsEnabled = _openFile.IsEnabled = !busy;
        UpdateCanFind();
    }

    private void ShowError(string? text)
    {
        ErrorText.Text = text;
        ErrorText.IsVisible = text != null;
    }

    private void ShowInput()
    {
        MinHeight = 0;
        SizeToContent = SizeToContent.Height;
        Content = _input;
    }

    internal async Task FindAsync()
    {
        if (_busy || (LinkText.Length == 0 && ListText.Length == 0)) return;
        string link = LinkText, list = ListText;
        ShowError(null);
        SetBusy(true);
        try
        {
            var ct = _closed.Token;
            var playlist = link.Length > 0
                ? await _services.Load(link, ct)
                : new ExternalPlaylist("", await Task.Run(() => TrackListText.Parse(list), ct));
            if (playlist.Tracks.Count == 0) { ShowError(L.T("В списке нет треков.")); return; }
            var rows = await _services.Match(playlist, ct);
            ct.ThrowIfCancellationRequested();
            ShowResults(playlist, rows);
        }
        catch (OperationCanceledException) { } // окно закрыли
        catch (YandexMusicException ex) { ShowError(ex.Message); }
        catch (Exception ex)
        {
            AppLog.Error("Найти треки: поиск не удался", ex);
            ShowError(ex.Message);
        }
        finally { SetBusy(false); }
    }

    private async Task OpenListFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Список треков"),
            FileTypeFilter = [new FilePickerFileType(L.T("Список треков")) { Patterns = ["*.txt", "*.csv"] }],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) await LoadListFileAsync(path);
    }

    internal async Task LoadListFileAsync(string path)
    {
        ShowError(null);
        try
        {
            var text = await Task.Run(async () => new FileInfo(path).Length > MaxListFile ? null
                : TrackListText.Decode(await File.ReadAllBytesAsync(path, _closed.Token)), _closed.Token);
            if (text == null) ShowError(L.F("Файл «{0}» слишком большой для списка треков.", Path.GetFileName(path)));
            else ListBoxText.Text = text;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"Список треков не открыт: {ex.Message}");
            ShowError(L.F("Не удалось открыть файл «{0}»: {1}", Path.GetFileName(path), ex.Message));
        }
    }

    // ── Итог ─────────────────────────────────────────────────────────────────

    private DockPanel BuildOutput()
    {
        AutomationProperties.SetName(NameBox, L.T("Название плейлиста"));
        Results.ItemTemplate = new FuncDataTemplate<Row>((row, _) => row == null ? null : BuildRow(row));
        CopyButton.Click += async (_, _) =>
        {
            if (Clipboard is { } clipboard) await clipboard.SetTextAsync(LeftOutText);
        };
        _save.Click += async (_, _) => await SaveLeftOutAsync();
        ShowButton.Click += async (_, _) =>
        {
            var ids = ChosenIds;
            Close();
            await _services.Show(ids);
        };
        CreateButton.Click += async (_, _) => await CreateAsync();
        var back = new Button { Content = L.T("Назад") };
        back.Click += (_, _) => ShowInput();
        var cancel = new Button { Content = L.T("Отмена"), IsCancel = true };
        cancel.Click += (_, _) => Close();

        var top = new StackPanel
        {
            Spacing = 8, Margin = new Thickness(0, 0, 0, 10),
            Children = { new TextBlock { Text = L.T("Название плейлиста") }, NameBox, Summary, _hint, Incomplete },
        };
        var bottom = new StackPanel
        {
            Spacing = 10, Margin = new Thickness(0, 10, 0, 0),
            Children = { Bar([CopyButton, _save], []), Bar([back], [cancel, ShowButton, CreateButton]) },
        };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        return new DockPanel { Margin = new Thickness(20), Children = { top, bottom, Results } };
    }

    private void ShowResults(ExternalPlaylist playlist, IReadOnlyList<Row> rows)
    {
        _rows = rows;
        _choices.Clear();
        foreach (var r in rows.Where(r => r.Result == ExternalMatch.Kind.Found && r.Candidates.Count > 0)) _choices[r.Number] = r.Candidates[0].Id;
        int Count(ExternalMatch.Kind kind) => rows.Count(r => r.Result == kind);
        Summary.Text = L.F("Найдено: {0} · похожих: {1} · не найдено: {2}",
            Count(ExternalMatch.Kind.Found), Count(ExternalMatch.Kind.Similar), Count(ExternalMatch.Kind.NotFound));
        _hint.IsVisible = Count(ExternalMatch.Kind.Similar) > 0;
        NameBox.Text = playlist.IsSingleTrack ? playlist.Name
            : playlist.Name.Length == 0 ? L.T("Плейлист из списка") : L.F("Яндекс: {0}", playlist.Name);
        Incomplete.IsVisible = playlist.IsIncomplete;
        Incomplete.Text = playlist.IsIncomplete
            ? L.F("Яндекс Музыка отдала {0} из {1} треков — остальные в список не попали.", playlist.Tracks.Count, playlist.DeclaredCount) : null;
        Results.ItemsSource = rows;
        UpdateChosen();
        SizeToContent = SizeToContent.Manual;
        MinHeight = 420;
        Height = 600;
        Content = _output;
    }

    private void UpdateChosen()
    {
        var count = ChosenIds.Count;
        CreateButton.Content = L.F("Создать плейлист ({0})", count);
        CreateButton.IsEnabled = ShowButton.IsEnabled = count > 0;
        CopyButton.IsEnabled = _save.IsEnabled = _rows.Count > _choices.Count;
    }

    private DockPanel BuildRow(Row row)
    {
        var (mark, color, meaning) = row.Result switch
        {
            ExternalMatch.Kind.Found => ("✓", (IBrush?)Application.Current?.FindResource("Accent"), L.T("Найден")),
            ExternalMatch.Kind.Similar => ("?", Brushes.Orange, L.T("Есть похожие")),
            _ => ("✕", _secondary, L.T("Не найден")),
        };
        var number = new TextBlock { Text = $"{row.Number}", Width = 34, TextAlignment = TextAlignment.Right, Foreground = _secondary };
        var icon = new TextBlock { Text = mark, Width = 26, TextAlignment = TextAlignment.Center, FontWeight = FontWeight.Bold, Foreground = color };
        ToolTip.SetTip(icon, meaning);
        AutomationProperties.SetName(icon, meaning);
        var name = new TextBlock { Text = row.Item.DisplayName, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(name, row.Item.DisplayName);
        var text = new StackPanel { Spacing = 3, Children = { name } };
        if (row.Result == ExternalMatch.Kind.NotFound) name.Foreground = _secondary;
        else if (row.Result == ExternalMatch.Kind.Found)
            text.Children.Add(new TextBlock { Text = row.Candidates.FirstOrDefault()?.Label, FontSize = 12, Foreground = _secondary, TextTrimming = TextTrimming.CharacterEllipsis });
        else
        {
            var choice = new ComboBox
            {
                ItemsSource = row.Candidates.Select(c => c.Label).Prepend(L.T("Не добавлять")).ToList(),
                HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12,
                SelectedIndex = _choices.TryGetValue(row.Number, out var id) ? row.Candidates.ToList().FindIndex(c => c.Id == id) + 1 : 0,
            };
            AutomationProperties.SetName(choice, L.F("Какой трек добавить вместо «{0}»", row.Item.DisplayName));
            choice.SelectionChanged += (_, _) =>
            {
                if (choice.SelectedIndex >= 0) Choose(row.Number, choice.SelectedIndex == 0 ? null : row.Candidates[choice.SelectedIndex - 1].Id);
            };
            text.Children.Add(choice);
        }
        DockPanel.SetDock(number, Dock.Left);
        DockPanel.SetDock(icon, Dock.Left);
        return new DockPanel { Children = { number, icon, text } };
    }

    internal async Task CreateAsync()
    {
        if (_busy || ChosenIds.Count == 0) return;
        _busy = true;
        CreateButton.IsEnabled = false;
        try
        {
            var name = NameBox.Text?.Trim() is { Length: > 0 } typed ? typed : L.T("Плейлист из Яндекс Музыки");
            if (await _services.Create(name, ChosenIds)) Close();
        }
        finally
        {
            _busy = false;
            UpdateChosen();
        }
    }

    private async Task SaveLeftOutAsync()
    {
        var name = string.Concat(L.F("Не найдено — {0}", NameBox.Text).Select(c => Path.GetInvalidFileNameChars().Contains(c) || "<>:\"/\\|?*".Contains(c) ? '-' : c));
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("Сохранить ненайденные треки"), SuggestedFileName = name + ".txt", DefaultExtension = "txt",
            FileTypeChoices = [new FilePickerFileType(L.T("Список треков")) { Patterns = ["*.txt"] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try { await File.WriteAllTextAsync(path, LeftOutText + Environment.NewLine, new System.Text.UTF8Encoding(false)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"Список не сохранён: {ex.Message}");
            await MessageWindow.Show(this, L.T("Список не сохранён"), ex.Message);
        }
    }
}
