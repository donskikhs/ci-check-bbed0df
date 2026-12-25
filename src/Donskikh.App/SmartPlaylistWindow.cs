using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Donskikh.Core.Playlists;

namespace Donskikh.App;

/// <summary>
/// Правила умного плейлиста (как <c>SmartPlaylistBuilderView</c> на Mac): «все / любое / ни одно из»,
/// строки «поле — условие — значение», сортировка и предел. Число подходящих треков считается при наборе.
/// Вложенные группы правил (из Mac или Serato) сохраняются как есть, хотя здесь не показываются.
/// </summary>
public sealed class SmartPlaylistWindow : Window
{
    private static readonly (SmartField Field, string Title)[] Fields =
    [
        (SmartField.Title, L.T("Название")), (SmartField.Artist, L.T("Исполнитель")), (SmartField.Album, L.T("Альбом")),
        (SmartField.AlbumArtist, L.T("Исполнитель альбома")), (SmartField.Genre, L.T("Жанр")), (SmartField.Year, L.T("Год")),
        (SmartField.Bpm, "BPM"), (SmartField.Key, L.T("Тональность")), (SmartField.Camelot, "Camelot"),
        (SmartField.Duration, L.T("Длительность, с")), (SmartField.Format, L.T("Формат")), (SmartField.FileSize, L.T("Размер, байт")),
        (SmartField.Bitrate, L.T("Битрейт, бит/с")), (SmartField.SampleRate, L.T("Частота, Гц")),
        (SmartField.Rating, L.T("Рейтинг")), (SmartField.PlayCount, L.T("Прослушивания")), (SmartField.DateAdded, L.T("Добавлен")),
        (SmartField.LastPlayed, L.T("Последнее прослушивание")), (SmartField.ReplayGain, "ReplayGain, dB"),
        (SmartField.Comment, L.T("Комментарий")), (SmartField.Composer, L.T("Композитор")),
        (SmartField.Grouping, L.T("Группировка")), (SmartField.Label, L.T("Лейбл")), (SmartField.Remixer, L.T("Ремиксер")),
        (SmartField.FileName, L.T("Имя файла")), (SmartField.Folder, L.T("Папка медиатеки (номер)")),
        (SmartField.HasBpm, L.T("Есть BPM")), (SmartField.HasKey, L.T("Есть тональность")),
        (SmartField.HasBeatgrid, L.T("Есть сетка долей")), (SmartField.BeatgridConfidence, L.T("Надёжность сетки")),
        (SmartField.Explicit, "18+ (Explicit)"),
    ];

    private static readonly (SmartOperator Op, string Title)[] Operators =
    [
        (SmartOperator.Contains, L.T("содержит")), (SmartOperator.DoesNotContain, L.T("не содержит")), (SmartOperator.EqualTo, L.T("равно")),
        (SmartOperator.NotEqualTo, L.T("не равно")), (SmartOperator.BeginsWith, L.T("начинается с")), (SmartOperator.EndsWith, L.T("заканчивается на")),
        (SmartOperator.GreaterThan, L.T("больше")), (SmartOperator.GreaterOrEqual, L.T("не меньше")), (SmartOperator.LessThan, L.T("меньше")),
        (SmartOperator.LessOrEqual, L.T("не больше")), (SmartOperator.Between, L.T("между")),
        (SmartOperator.Before, L.T("до даты")), (SmartOperator.After, L.T("после даты")),
        (SmartOperator.IsEmpty, L.T("пусто")), (SmartOperator.IsNotEmpty, L.T("не пусто")),
        (SmartOperator.WithinLastDays, L.T("за последние (дней)")), (SmartOperator.NotPlayedForDays, L.T("не играл (дней)")),
    ];

    private static bool IsDate(SmartField f) => f is SmartField.DateAdded or SmartField.LastPlayed;

    private static bool IsFlag(SmartField f) => f is SmartField.HasBpm or SmartField.HasKey or SmartField.HasBeatgrid or SmartField.Explicit;

    /// <summary>Условия для поля — как <c>operators(for:)</c> на Mac: текст, даты, «да/нет», числа.</summary>
    internal static IReadOnlyList<SmartOperator> OperatorsFor(SmartField field) => field switch
    {
        SmartField.Title or SmartField.Artist or SmartField.Album or SmartField.AlbumArtist or SmartField.Genre or SmartField.Format
            or SmartField.Key or SmartField.Camelot or SmartField.Comment or SmartField.Composer or SmartField.Grouping
            or SmartField.Label or SmartField.Remixer or SmartField.FileName =>
            [SmartOperator.Contains, SmartOperator.DoesNotContain, SmartOperator.EqualTo, SmartOperator.NotEqualTo,
             SmartOperator.BeginsWith, SmartOperator.EndsWith, SmartOperator.IsEmpty, SmartOperator.IsNotEmpty],
        SmartField.DateAdded =>
            [SmartOperator.WithinLastDays, SmartOperator.Before, SmartOperator.After, SmartOperator.Between, SmartOperator.IsEmpty, SmartOperator.IsNotEmpty],
        SmartField.LastPlayed =>
            [SmartOperator.WithinLastDays, SmartOperator.NotPlayedForDays, SmartOperator.Before, SmartOperator.After, SmartOperator.Between,
             SmartOperator.IsEmpty, SmartOperator.IsNotEmpty],
        _ when IsFlag(field) => [SmartOperator.EqualTo, SmartOperator.NotEqualTo],
        _ => [SmartOperator.EqualTo, SmartOperator.NotEqualTo, SmartOperator.GreaterThan, SmartOperator.GreaterOrEqual, SmartOperator.LessThan,
              SmartOperator.LessOrEqual, SmartOperator.Between, SmartOperator.IsEmpty, SmartOperator.IsNotEmpty],
    };

    private static string OperatorTitle(SmartOperator op) => Operators.First(o => o.Op == op).Title;

    /// <summary>Дата в правиле хранится секундами Unix (как в базе); в окне — «ГГГГ-ММ-ДД».</summary>
    internal static string DateText(string raw) =>
        long.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            : raw;

    internal static string DateValue(string text) =>
        DateTime.TryParseExact(text.Trim(), ["yyyy-MM-dd", "dd.MM.yyyy", "yyyy-M-d", "d.M.yyyy"], System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeLocal, out var date)
            ? new DateTimeOffset(date).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)
            : text.Trim();

    private static bool UsesDateText(SmartField f, SmartOperator o) => IsDate(f) && o is SmartOperator.Before or SmartOperator.After or SmartOperator.Between;

    private readonly Func<SmartPlaylistDefinition, Task<int?>> _count;
    private readonly SmartPlaylistDefinition _original;
    private readonly TextBox _name = new();
    private readonly ComboBox _match = new() { ItemsSource = new[] { L.T("всем условиям"), L.T("любому условию"), L.T("ни одному условию") }, SelectedIndex = 0 };
    private readonly StackPanel _rows = new() { Spacing = 6 };
    private readonly ComboBox _sort = new() { MinWidth = 180 };
    private readonly CheckBox _desc = new() { Content = L.T("по убыванию") };
    private readonly TextBox _limit = new() { Width = 80, PlaceholderText = L.T("без предела") };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public sealed record Result(string Name, SmartPlaylistDefinition Definition);

    private SmartPlaylistWindow(string name, SmartPlaylistDefinition definition, Func<SmartPlaylistDefinition, Task<int?>> count)
    {
        _count = count;
        _original = definition;
        Title = L.T("Умный плейлист");
        Width = 800;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        _name.Text = name;
        _match.SelectedIndex = (int)definition.Root.Operation;
        _sort.ItemsSource = new[] { L.T("как в медиатеке") }.Concat(Fields.Select(f => f.Title)).ToList();
        _sort.SelectedIndex = definition.SortField is { } sf ? Array.FindIndex(Fields, f => f.Field == sf) + 1 : 0;
        _desc.IsChecked = definition.Descending;
        _limit.Text = definition.Limit?.ToString() ?? "";
        foreach (var rule in definition.Root.Rules) AddRow(rule);
        if (definition.Root.Rules.Count == 0) AddRow(new SmartRule { Field = SmartField.Genre, Operator = SmartOperator.Contains });

        _debounce.Tick += async (_, _) => { _debounce.Stop(); await Recount(); };
        _match.SelectionChanged += (_, _) => Changed();
        _sort.SelectionChanged += (_, _) => Changed();
        _desc.IsCheckedChanged += (_, _) => Changed();
        _limit.TextChanged += (_, _) => Changed();

        var add = new Button { Content = L.T("+ Условие") };
        add.Click += (_, _) => { AddRow(new SmartRule { Field = SmartField.Artist, Operator = SmartOperator.Contains }); Changed(); };
        var cancel = new Button { Content = L.T("Отмена") };
        cancel.Click += (_, _) => Close(null);
        var save = new Button { Content = L.T("Сохранить"), IsDefault = true };
        save.Classes.Add("accent");
        save.Click += (_, _) => Save();

        var nested = definition.Root.Groups.Count > 0
            ? new TextBlock { Text = L.F("Плюс вложенных групп условий: {0} (из Mac или Serato) — сохраняются как есть.", definition.Root.Groups.Count), FontSize = 11, Foreground = Brushes.Gray }
            : null;
        var content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 10,
            Children =
            {
                Row(new TextBlock { Text = L.T("Название"), Width = 90, VerticalAlignment = VerticalAlignment.Center }, _name),
                Row(new TextBlock { Text = L.T("Треки, подходящие"), VerticalAlignment = VerticalAlignment.Center }, _match),
                _rows, add,
            },
        };
        if (nested != null) content.Children.Add(nested);
        content.Children.Add(Row(new TextBlock { Text = L.T("Сортировка"), VerticalAlignment = VerticalAlignment.Center }, _sort, _desc,
            new TextBlock { Text = L.T("Не больше"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) }, _limit));
        content.Children.Add(_status);
        var buttons = Row(cancel, save);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var root = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        buttons.Margin = new Thickness(18, 0, 18, 18);
        root.Children.Add(buttons);
        root.Children.Add(new ScrollViewer { Content = content });
        Content = root;
        Opened += async (_, _) => await Recount();
    }

    private static StackPanel Row(params Control[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var i in items) row.Children.Add(i);
        return row;
    }

    private void AddRow(SmartRule rule)
    {
        var field = new ComboBox { ItemsSource = Fields.Select(f => f.Title).ToList(), Width = 210 };
        field.SelectedIndex = Math.Max(0, Array.FindIndex(Fields, f => f.Field == rule.Field));
        var op = new ComboBox { Width = 180 };
        var value = new TextBox { Width = 140 };
        var second = new TextBox { Width = 100, PlaceholderText = L.T("до") };
        var flag = new CheckBox { Content = L.T("да"), VerticalAlignment = VerticalAlignment.Center };
        var remove = new Button { Content = "✕" };
        ToolTip.SetTip(remove, L.T("Убрать условие"));
        var row = Row(field, op, value, flag, second, remove);
        var ops = new List<SmartOperator>();
        var filling = false;
        SmartField CurrentField() => Fields[Math.Max(0, field.SelectedIndex)].Field;
        SmartOperator CurrentOp() => op.SelectedIndex >= 0 && op.SelectedIndex < ops.Count ? ops[op.SelectedIndex] : ops.FirstOrDefault();
        void FillOperators(SmartOperator wanted)
        {
            filling = true;
            ops = OperatorsFor(CurrentField()).ToList();
            op.ItemsSource = ops.Select(OperatorTitle).ToList();
            op.SelectedIndex = Math.Max(0, ops.IndexOf(wanted));
            filling = false;
        }
        void Visibility()
        {
            var f = CurrentField();
            var o = CurrentOp();
            var hasValue = o is not (SmartOperator.IsEmpty or SmartOperator.IsNotEmpty);
            flag.IsVisible = hasValue && IsFlag(f);
            value.IsVisible = hasValue && !IsFlag(f);
            second.IsVisible = o == SmartOperator.Between;
            value.PlaceholderText = second.PlaceholderText = UsesDateText(f, o) ? L.T("ГГГГ-ММ-ДД") : "";
            if (!second.IsVisible) second.PlaceholderText = L.T("до");
        }
        FillOperators(rule.Operator);
        var dateText = UsesDateText(rule.Field, rule.Operator);
        value.Text = dateText ? DateText(rule.Value) : rule.Value;
        second.Text = rule.SecondValue is { } sv ? (dateText ? DateText(sv) : sv) : "";
        flag.IsChecked = rule.Value is "1" or "true" || (IsFlag(rule.Field) && rule.Value.Length == 0);
        Visibility();
        row.Tag = (Func<SmartRule>)(() =>
        {
            var f = CurrentField();
            var o = CurrentOp();
            // Дата не тронута — прежнее значение как есть (из Mac или Serato оно может быть не ровно полночью).
            string Text(TextBox box, string? original) =>
                !UsesDateText(f, o) ? box.Text?.Trim() ?? ""
                : original != null && UsesDateText(rule.Field, rule.Operator) && box.Text == DateText(original) ? original
                : DateValue(box.Text ?? "");
            return new SmartRule
            {
                Field = f, Operator = o,
                Value = IsFlag(f) ? (flag.IsChecked == true ? "1" : "0") : Text(value, rule.Value),
                SecondValue = o == SmartOperator.Between ? Text(second, rule.SecondValue) : null,
            };
        });
        field.SelectionChanged += (_, _) => { FillOperators(CurrentOp()); Visibility(); Changed(); };
        op.SelectionChanged += (_, _) => { if (filling) return; Visibility(); Changed(); };
        value.TextChanged += (_, _) => Changed();
        second.TextChanged += (_, _) => Changed();
        flag.IsCheckedChanged += (_, _) => Changed();
        remove.Click += (_, _) => { _rows.Children.Remove(row); Changed(); };
        _rows.Children.Add(row);
    }

    private void Changed()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private SmartPlaylistDefinition Build()
    {
        var rules = new List<SmartRule>();
        foreach (var child in _rows.Children.OfType<StackPanel>())
            if (child.Tag is Func<SmartRule> read) rules.Add(read());
        return new SmartPlaylistDefinition
        {
            Root = new SmartRuleGroup { Operation = (SmartGroupOperator)Math.Max(0, _match.SelectedIndex), Rules = rules, Groups = _original.Root.Groups },
            SortField = _sort.SelectedIndex > 0 ? Fields[_sort.SelectedIndex - 1].Field : null,
            Descending = _desc.IsChecked == true,
            Limit = int.TryParse(_limit.Text, out var l) && l > 0 ? l : null,
        };
    }

    private async Task Recount()
    {
        try
        {
            var count = await _count(Build());
            _status.Text = count is { } n ? L.F("Подходит: {0}", MainWindow.Plural(n, "трек", "трека", "треков")) : "";
            _status.Foreground = Brushes.Gray;
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
            _status.Foreground = Brushes.OrangeRed;
        }
    }

    private async void Save()
    {
        var name = _name.Text?.Trim();
        if (string.IsNullOrEmpty(name)) { _status.Text = L.T("Введите название"); return; }
        try
        {
            var definition = Build();
            SmartPlaylistSql.Compile(definition); // ошибки значений — до сохранения
            await Task.CompletedTask;
            Close(new Result(name, definition));
        }
        catch (SmartPlaylistSql.InvalidRuleException ex)
        {
            _status.Text = ex.Message;
            _status.Foreground = Brushes.OrangeRed;
        }
    }

    /// <summary>Правила так, как их сейчас соберёт окно (для тестов).</summary>
    internal SmartPlaylistDefinition BuildForTest() => Build();

    internal static SmartPlaylistWindow CreateForTest(SmartPlaylistDefinition definition) => new("Test", definition, _ => Task.FromResult<int?>(0));

    public static Task<Result?> Edit(Window owner, string name, SmartPlaylistDefinition definition,
        Func<SmartPlaylistDefinition, Task<int?>> count) =>
        new SmartPlaylistWindow(name, definition, count).ShowDialog<Result?>(WindowOwner.Visible(owner));
}
