using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// «Доступна новая версия» — как окно обновления на Mac: что исправлено и что нового, «Скачать и установить»,
/// «Пропустить эту версию», «Позже». Скачанный установщик запускается сам и закрывает плеер.
/// </summary>
public sealed class UpdateWindow : Window
{
    private readonly UpdateService _service;
    private readonly AppRelease _release;
    private readonly Button _install = new() { Content = L.T("Скачать и установить"), IsDefault = true };
    private readonly Button _skip = new() { Content = L.T("Пропустить эту версию") };
    private readonly Button _later = new() { Content = L.T("Позже") };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, IsVisible = false, Height = 6 };
    private readonly TextBlock _status = new() { FontSize = 12, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };
    private CancellationTokenSource? _cts;

    /// <summary>Установщик запущен — плеер закрывается (установщик заменит файлы).</summary>
    public event Action? InstallerStarted;

    public UpdateWindow(UpdateService service, AppRelease release)
    {
        _service = service;
        _release = release;
        Title = L.T("Доступна новая версия");
        Width = 560;
        Height = 520;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        _install.Classes.Add("accent");
        _install.Click += async (_, _) => await InstallAsync();
        _skip.Click += (_, _) => { UpdateService.Skip(_release); Close(); };
        _later.Click += (_, _) => Close();
        Closed += (_, _) => _cts?.Cancel();
        var size = release.SetupSize is > 0 ? L.F(" · {0:0.0} МБ", release.SetupSize.Value / 1048576.0) : "";
        var layout = new DockPanel { Margin = new Thickness(20) };
        var header = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(0, 0, 0, 12),
            Children =
            {
                new TextBlock { Text = $"DONSKIKH Media Player {release.Version}", FontSize = 18, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = L.F("У вас — {0}", service.CurrentVersion) + size, Foreground = Brushes.Gray },
                new TextBlock { Text = L.T("Что исправлено и что нового"), FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 0) },
            },
        };
        DockPanel.SetDock(header, Dock.Top);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _skip, _later, _install } };
        var bottom = new StackPanel { Spacing = 8, Margin = new Thickness(0, 12, 0, 0), Children = { _progress, _status, buttons } };
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(header);
        layout.Children.Add(bottom);
        layout.Children.Add(new ScrollViewer
        {
            Content = new SelectableTextBlock { Text = NotesText(release.Notes), TextWrapping = TextWrapping.Wrap },
        });
        Content = layout;
        if (release.SetupUrl == null) _install.Content = L.T("Открыть страницу выпуска");
    }

    /// <summary>Markdown заметок → простой текст (заголовки без «#», пункты — «•»).</summary>
    public static string NotesText(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "—";
        var lines = markdown.Replace("\r", "").Split('\n').Select(line =>
        {
            var t = line.TrimEnd();
            var trimmed = t.TrimStart();
            if (trimmed.StartsWith('#')) return trimmed.TrimStart('#').Trim();
            if (trimmed.StartsWith("- ") || trimmed.StartsWith("* ")) return new string(' ', t.Length - trimmed.Length) + "• " + trimmed[2..];
            return t;
        });
        return string.Join("\n", lines).Replace("**", "").Trim();
    }

    private async Task InstallAsync()
    {
        if (_release.SetupUrl == null)
        {
            if (_release.PageUrl.Length > 0) await Launcher.LaunchUriAsync(new Uri(_release.PageUrl));
            Close();
            return;
        }
        _install.IsEnabled = _skip.IsEnabled = false;
        _progress.IsVisible = true;
        _status.Text = L.T("Скачивание обновления…");
        _cts = new CancellationTokenSource();
        try
        {
            var path = await _service.DownloadAsync(_release, new Progress<double>(p => _progress.Value = p), ct: _cts.Token);
            _status.Text = L.T("Запускается установщик — плеер закроется сам.");
            UpdateService.RunInstaller(path);
            InstallerStarted?.Invoke();
            Close();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("Обновление не скачано", ex);
            _status.Text = L.F("Не удалось скачать обновление: {0}", ex.Message);
            _install.IsEnabled = _skip.IsEnabled = true;
            _progress.IsVisible = false;
        }
    }
}
