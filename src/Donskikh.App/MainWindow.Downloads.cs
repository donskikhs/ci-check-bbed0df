using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// «Загрузки» в разделе «Папки»: аудиофайлы, скачанные вчера и сегодня. Сама папка в медиатеку не добавляется и не
/// анализируется — только файл, который включили, поставили в очередь или положили в плейлист.
/// </summary>
public partial class MainWindow
{
    private const string DownloadsKey = "downloads";
    private DownloadsPage? _downloads;

    /// <summary>На Mac (разработка и тесты) чужие «Загрузки» не читаются.</summary>
    private static string? DownloadsPath() =>
        OperatingSystem.IsWindows() || FreshDownloads.FolderForTest != null ? FreshDownloads.Folder() : null;

    internal DownloadsPage? Downloads => _downloads;

    private DownloadsPage ShowDownloads()
    {
        _downloads ??= new DownloadsPage(this);
        _ = _downloads.RefreshAsync();
        return _downloads;
    }

    internal async Task PlayDownloadedAsync(IReadOnlyList<string> paths) => await GuardAsync(() => OpenPathsAsync(paths));

    internal async Task QueueDownloadedAsync(IReadOnlyList<string> paths, bool next) => await GuardAsync(async () =>
    {
        var tracks = await ImportedAsync(paths);
        if (_player != null && tracks.Count > 0) QueueTracks(_player, tracks, next);
    });

    internal async Task DownloadedToPlaylistAsync(IReadOnlyList<string> paths, long? playlistId) => await GuardAsync(async () =>
    {
        var ids = (await ImportedAsync(paths)).Select(t => t.Id).ToList();
        if (ids.Count == 0) return;
        if (playlistId is { } id) await AddToPlaylistAsync(id, ids); else await CreatePlaylistAsync(null, ids);
    });

    private async Task<List<Track>> ImportedAsync(IReadOnlyList<string> paths)
    {
        var ids = await ImportDroppedAsync(paths);
        var byId = _all.ToDictionary(t => t.Id);
        return ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
    }

    private async Task GuardAsync(Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex)
        {
            AppLog.Error("Загрузки: действие не выполнено", ex);
            StatusText.Text = ex.Message;
        }
    }

    internal IReadOnlyList<Playlist> RegularPlaylists => _playlists.Where(p => !p.IsSmart).ToList();
    internal static void RevealFile(string path) => Reveal(path);

    /// <summary>Список свежих загрузок: двойной щелчок — играть, правый — меню, перетащить — в очередь или плейлист.</summary>
    internal sealed class DownloadsPage : UserControl
    {
        private readonly MainWindow _main;
        private readonly TextBlock _note = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        private CancellationTokenSource? _cts;
        private PointerPressedEventArgs? _press;
        private Point _pressAt;

        public ListBox List { get; } = new() { SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent };
        public IReadOnlyList<DownloadedFile> Files { get; private set; } = [];
        public string Note => _note.Text ?? "";

        public DownloadsPage(MainWindow main)
        {
            _main = main;
            _note.Foreground = main.Res("TextSecondary");
            List.ItemTemplate = new FuncDataTemplate<DownloadedFile>((_, _) => Row());
            List.DoubleTapped += (_, e) =>
            {
                if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is DownloadedFile file) _ = main.PlayDownloadedAsync([file.Path]);
            };
            List.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || Selected() is not { Count: > 0 } paths) return;
                e.Handled = true;
                _ = main.PlayDownloadedAsync(paths);
            }, RoutingStrategies.Tunnel);
            var menu = new ContextMenu();
            menu.Opening += (_, e) => { BuildMenu(menu); if (menu.Items.Count == 0) e.Cancel = true; };
            List.ContextMenu = menu;
            SetupDrag();

            var refresh = new Button { Content = L.T("Обновить") };
            refresh.Click += (_, _) => _ = RefreshAsync();
            DockPanel.SetDock(refresh, Dock.Right);
            var header = new DockPanel
            {
                Margin = new Thickness(0, 0, 0, 12),
                Children =
                {
                    refresh,
                    new StackPanel
                    {
                        Spacing = 4,
                        Children =
                        {
                            new TextBlock { Text = L.T("Загрузки"), FontSize = 22, FontWeight = FontWeight.SemiBold },
                            _note,
                        },
                    },
                },
            };
            DockPanel.SetDock(header, Dock.Top);
            Content = new DockPanel { Margin = new Thickness(28, 20), Children = { header, List } };
        }

        public IReadOnlyList<string> Selected()
        {
            var chosen = List.SelectedItems?.OfType<DownloadedFile>().ToHashSet() ?? [];
            return Files.Where(chosen.Contains).Select(f => f.Path).ToList(); // в порядке списка, а не щелчков
        }

        public async Task RefreshAsync()
        {
            _cts?.Cancel();
            var cts = _cts = new CancellationTokenSource();
            var folder = DownloadsPath();
            IReadOnlyList<DownloadedFile> files = [];
            string? problem = null;
            if (folder == null) problem = L.T("Папка «Загрузки» не найдена.");
            else
                try { files = await Task.Run(() => FreshDownloads.Find(folder, DateTime.Now, cts.Token), cts.Token); }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"«Загрузки» не прочитаны: {ex.Message}");
                    problem = ex.Message;
                }
            if (cts.IsCancellationRequested) return;
            if (!files.SequenceEqual(Files))
            {
                var chosen = Selected().ToHashSet();
                Files = files;
                List.ItemsSource = files;
                foreach (var f in files.Where(f => chosen.Contains(f.Path))) List.SelectedItems?.Add(f);
            }
            _note.Text = problem ?? (files.Count == 0
                ? L.T("Вчера и сегодня музыка не скачивалась.")
                : L.T("Скачано вчера и сегодня. В медиатеку попадёт только то, что вы включите или добавите."));
        }

        private Control Row()
        {
            var name = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var info = new TextBlock { FontSize = 11, Foreground = _main.Res("TextSecondary"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 4, 0) };
            DockPanel.SetDock(info, Dock.Right);
            var row = new DockPanel { Background = Brushes.Transparent, Children = { info, name } };
            row.DataContextChanged += (_, _) =>
            {
                if (row.DataContext is not DownloadedFile f) return;
                name.Text = f.Name;
                var day = f.When.Date == DateTime.Today ? L.T("сегодня") : L.T("вчера");
                info.Text = $"{day}, {f.When:HH:mm} · {L.F("{0:0.0} МБ", f.Size / 1048576.0)}";
                ToolTip.SetTip(row, f.Path);
            };
            return row;
        }

        internal void BuildMenu(ContextMenu menu)
        {
            menu.Items.Clear();
            var paths = Selected();
            if (paths.Count == 0) return;
            AddItem(menu, L.T("Воспроизвести"), () => _ = _main.PlayDownloadedAsync(paths));
            AddItem(menu, L.T("Играть следующим"), () => _ = _main.QueueDownloadedAsync(paths, next: true));
            _main.AddAfterPlayingItem(menu, true, async into => await _main.PlaceAfterPlayingAsync((await _main.ImportedAsync(paths)).Select(t => t.Id).ToList(), into));
            AddItem(menu, L.T("В конец очереди"), () => _ = _main.QueueDownloadedAsync(paths, next: false));
            menu.Items.Add(new Separator());
            var add = new MenuItem { Header = L.T("Добавить в плейлист") };
            AddItem(add, L.T("Новый плейлист из выбранных…"), () => _ = _main.DownloadedToPlaylistAsync(paths, null));
            if (_main.PlaylistTargets() is { Count: > 0 } targets)
            {
                add.Items.Add(new Separator());
                foreach (var (p, path) in targets) AddItem(add, path, () => _ = _main.DownloadedToPlaylistAsync(paths, p.Id));
            }
            menu.Items.Add(add);
            menu.Items.Add(new Separator());
            AddItem(menu, OperatingSystem.IsWindows() ? L.T("Показать в Проводнике") : L.T("Показать в Finder"), () => RevealFile(paths[0]));
        }

        // ── Перетаскивание ────────────────────────────────────────────────────

        private void SetupDrag()
        {
            List.AddHandler(PointerPressedEvent, (_, e) =>
            {
                var onRow = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) != null;
                _press = onRow && e.ClickCount == 1 && e.GetCurrentPoint(List).Properties.IsLeftButtonPressed ? e : null;
                _pressAt = e.GetPosition(List);
            }, RoutingStrategies.Tunnel, handledEventsToo: true);
            List.AddHandler(PointerReleasedEvent, (_, _) => _press = null, RoutingStrategies.Tunnel, handledEventsToo: true);
            List.AddHandler(PointerMovedEvent, (_, e) =>
            {
                if (_press is not { } press || !e.GetCurrentPoint(List).Properties.IsLeftButtonPressed) return;
                var p = e.GetPosition(List);
                if (Math.Abs(p.X - _pressAt.X) < DragThreshold && Math.Abs(p.Y - _pressAt.Y) < DragThreshold) return;
                _press = null;
                if (Selected() is { Count: > 0 } paths) _ = _main.GuardAsync(() => DragAsync(press, paths));
            }, RoutingStrategies.Tunnel, handledEventsToo: true);
            // Отпустили над самим списком — ничего: иначе окно приняло бы файл как брошенный в медиатеку.
            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragOverEvent, (_, e) => { e.DragEffects = DragDropEffects.None; e.Handled = true; });
            AddHandler(DragDrop.DropEvent, (_, e) => e.Handled = true);
        }

        private async Task DragAsync(PointerPressedEventArgs press, IReadOnlyList<string> paths)
        {
            var data = new DataTransfer();
            foreach (var path in paths.Take(DragOutPlan.MaxFiles))
                if (await _main.StorageProvider.TryGetFileFromPathAsync(path) is { } file)
                {
                    var item = new DataTransferItem();
                    item.SetFile(file);
                    data.Add(item);
                }
            if (data.Items.Count > 0) await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy);
        }
    }
}
