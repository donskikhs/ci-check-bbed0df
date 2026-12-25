using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Donskikh.Core;
using Donskikh.Core.Database;

namespace Donskikh.App;

/// <summary>
/// «Резервные копии» — раздел вкладки «Медиатека» в настройках (как на Mac): частота автокопий (выключено / каждый
/// день / каждую неделю), список копий с «Восстановить» и «Удалить копию», «Сделать копию сейчас», «Открыть копию…»
/// из файла, «Показать в папке». Восстановление — при следующем запуске, с копией текущего состояния.
/// </summary>
public sealed class BackupsSettingsPanel : UserControl
{
    private readonly LibraryService _library;
    private readonly ListBox _list = new() { MaxHeight = 240, MinHeight = 120 };
    private readonly TextBlock _status = new() { FontSize = 12, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };
    private readonly Button _restore = new() { Content = L.T("Восстановить…"), IsEnabled = false };
    private readonly Button _delete = new() { Content = L.T("Удалить копию…"), IsEnabled = false };
    private readonly ComboBox _schedule = new() { MinWidth = 180 };
    private static readonly string[] Schedules = [UiSettings.BackupOff, UiSettings.BackupDaily, UiSettings.BackupWeekly];
    private bool _updating;

    /// <summary>Восстановление запланировано — предложить перезапуск (задаёт главное окно).</summary>
    public event Func<Task>? RestoreScheduled;

    public BackupsSettingsPanel(LibraryService library)
    {
        _library = library;
        _schedule.ItemsSource = new[] { L.T("Выключено"), L.T("Каждый день"), L.T("Каждую неделю") };
        _schedule.SelectionChanged += (_, _) =>
        {
            if (_updating || _schedule.SelectedIndex < 0) return;
            var ui = UiSettings.Load();
            (ui with { AutoBackup = Schedules[_schedule.SelectedIndex] }).Save();
            AppLog.Info($"Автокопии медиатеки: {Schedules[_schedule.SelectedIndex]}");
        };
        var create = new Button { Content = L.T("Сделать копию сейчас") };
        create.Click += async (_, _) => await CreateAsync();
        var open = new Button { Content = L.T("Открыть копию…") };
        open.Click += async (_, _) => await OpenFromFileAsync();
        var reveal = new Button { Content = OperatingSystem.IsWindows() ? L.T("Показать в Проводнике") : L.T("Показать в Finder") };
        reveal.Click += (_, _) =>
        {
            var dir = LibraryBackup.DirectoryFor(_library.Path);
            Directory.CreateDirectory(dir);
            MainWindow.RevealPath(dir, isFolder: true);
        };
        _restore.Click += async (_, _) => { if (Selected is { } b) await RestoreAsync(b.Path, b.Created.ToString("g", L.Culture)); };
        _delete.Click += async (_, _) => await DeleteAsync();
        _list.SelectionChanged += (_, _) => _restore.IsEnabled = _delete.IsEnabled = Selected != null;
        var scheduleRow = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(_schedule, Dock.Right);
        scheduleRow.Children.Add(_schedule);
        scheduleRow.Children.Add(new TextBlock { Text = L.T("Автоматически"), VerticalAlignment = VerticalAlignment.Center });
        Content = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                scheduleRow,
                _list,
                _status,
                new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8, Children = { create, open, reveal, _restore, _delete } },
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brushes.Gray,
                    Text = L.T("Копия хранит медиатеку целиком: треки, плейлисты, избранное, оценки, историю, метки и анализ. Перед каждым удалением треков или папок плеер тоже делает копию. Музыкальные файлы в копию не входят."),
                },
            },
        };
        Refresh();
    }

    private LibraryBackup.Info? Selected => _list.SelectedItem is ListBoxItem { Tag: LibraryBackup.Info b } ? b : null;

    /// <summary>Копии в списке (для проверок).</summary>
    internal IReadOnlyList<LibraryBackup.Info> Backups => _list.Items.OfType<ListBoxItem>().Select(i => (LibraryBackup.Info)i.Tag!).ToList();

    internal string StatusText => _status.Text ?? "";

    internal ComboBox ScheduleBox => _schedule;

    internal static string KindTitle(string kind) => kind switch
    {
        LibraryBackup.AutoKind => L.T("автоматическая"),
        LibraryBackup.ProtectiveKind => L.T("перед удалением"),
        LibraryBackup.RestoreKind => L.T("перед восстановлением"),
        LibraryBackup.RestoreKind + "-raw" => L.T("перед восстановлением"),
        LibraryRecovery.DamagedKind => L.T("повреждённая"),
        _ => L.T("вручную"),
    };

    internal void Refresh()
    {
        _updating = true;
        _schedule.SelectedIndex = Math.Max(0, Array.IndexOf(Schedules, UiSettings.Load().AutoBackup));
        _updating = false;
        _list.Items.Clear();
        foreach (var b in LibraryBackup.List(LibraryBackup.DirectoryFor(_library.Path)))
            _list.Items.Add(new ListBoxItem
            {
                Tag = b,
                Content = $"{b.Created.ToString("g", L.Culture)} · {KindTitle(b.Kind)} · {L.F("{0:0.0} МБ", b.Size / 1048576.0)}",
            });
        _status.Text = _list.Items.Count == 0 ? L.T("Копий пока нет.") : L.F("Копий: {0}", _list.Items.Count);
        _restore.IsEnabled = _delete.IsEnabled = false;
    }

    private Window Owner => TopLevel.GetTopLevel(this) as Window ?? throw new InvalidOperationException("Панель не в окне");

    private async Task CreateAsync()
    {
        string? message;
        try
        {
            var path = await _library.Run(r => LibraryBackup.Create(r.Database, LibraryBackup.ManualKind));
            message = L.F("Копия сделана: {0}", Path.GetFileName(path));
        }
        catch (LibraryBackup.BackupException ex) { message = ex.Message; }
        Refresh();
        _status.Text = message;
    }

    /// <summary>«Открыть копию…»: файл копии из любого места (другой компьютер, флешка) — проверка и восстановление.</summary>
    private async Task OpenFromFileAsync()
    {
        var files = await Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Открыть копию…"), AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(L.T("Копия медиатеки")) { Patterns = ["*.sqlite"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        await RestoreAsync(path, Path.GetFileName(path));
    }

    internal async Task<bool> RestoreAsync(string backupPath, string title, bool confirmed = false)
    {
        var text = L.F("Восстановить медиатеку из копии от {0}?\n\nПлеер перезапустится. Всё, что изменилось после этой копии (новые треки, плейлисты, история), пропадёт — но перед восстановлением будет сделана копия текущего состояния, к ней можно вернуться.", title);
        if (!confirmed && !await MessageWindow.Show(Owner, L.T("Восстановить медиатеку"), text, primary: L.T("Восстановить"), secondary: L.T("Отмена"))) return false;
        try
        {
            await Task.Run(() => LibraryBackup.ScheduleRestore(_library.Path, backupPath));
            AppLog.Info($"Запланировано восстановление медиатеки из {Path.GetFileName(backupPath)}");
            if (RestoreScheduled != null) await RestoreScheduled();
            return true;
        }
        catch (LibraryBackup.BackupException ex)
        {
            _status.Text = ex.Message;
            return false;
        }
    }

    private async Task DeleteAsync()
    {
        if (Selected is not { } b) return;
        if (!await MessageWindow.Show(Owner, L.T("Удалить копию"),
                L.F("Удалить копию медиатеки от {0}?\n\nЭто нельзя отменить. Медиатека и музыкальные файлы не меняются.", b.Created.ToString("g", L.Culture)),
                primary: L.T("Удалить"), secondary: L.T("Отмена"))) return;
        await DeleteBackupAsync(b.Path);
    }

    internal async Task DeleteBackupAsync(string path)
    {
        string message;
        try
        {
            await Task.Run(() => LibraryBackup.Delete(_library.Path, path));
            AppLog.Info($"Удалена копия медиатеки {Path.GetFileName(path)}");
            message = L.F("Копия удалена: {0}", Path.GetFileName(path));
        }
        catch (LibraryBackup.BackupException ex) { message = ex.Message; }
        Refresh();
        _status.Text = message;
    }
}
