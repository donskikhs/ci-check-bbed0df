using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Donskikh.Audio.Conversion;
using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Конвертация треков — как <c>ConvertSheet</c> на Mac: формат, частота, папка, прогресс «N из M», остановка,
/// результат можно добавить в медиатеку. Исходные файлы не меняются.
/// </summary>
public sealed class ConvertWindow : Window
{
    private readonly IReadOnlyList<Track> _tracks;
    private readonly Func<string, Task> _addToLibrary;
    private readonly ComboBox _format = new() { Width = 260 };
    private readonly ComboBox _rate = new() { ItemsSource = new[] { L.T("Как у исходного"), "44,1 кГц", "48 кГц" }, SelectedIndex = 0, Width = 160 };
    private readonly CheckBox _add = new() { Content = L.T("Добавить результат в медиатеку") };
    private readonly TextBlock _note = new() { FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, IsVisible = false };
    private readonly Button _start = new() { Content = L.T("Выбрать папку и начать…") };
    private readonly Button _stop = new() { Content = L.T("Остановить"), IsVisible = false };
    private readonly Button _reveal = new() { Content = L.T("Показать в папке"), IsVisible = false };
    private readonly List<ConversionFormat> _formats;
    private CancellationTokenSource? _cts;
    private string? _folder;

    public ConvertWindow(IReadOnlyList<Track> tracks, Func<string, Task> addToLibrary)
    {
        _tracks = tracks;
        _addToLibrary = addToLibrary;
        Title = tracks.Count == 1 ? L.T("Конвертировать трек") : L.F("Конвертировать треки: {0}", tracks.Count);
        Width = 560;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        _formats = ConversionFormats.All.Where(AudioConverter.IsAvailable).ToList();
        _format.ItemsSource = _formats.Select(f => L.T(f.Title())).ToList();
        _format.SelectedIndex = Math.Max(0, _formats.IndexOf(ConversionFormat.Mp3_320));
        _format.SelectionChanged += (_, _) => UpdateNote();
        _start.Click += async (_, _) => await StartAsync();
        _stop.Click += (_, _) => _cts?.Cancel();
        _reveal.Click += (_, _) => { if (_folder != null) Reveal(_folder); };
        var names = new TextBlock
        {
            Text = string.Join("\n", tracks.Take(5).Select(t => t.Title)) + (tracks.Count > 5 ? L.F("\n…и ещё {0}", tracks.Count - 5) : ""),
            Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap,
        };
        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                names,
                Row(L.T("Формат"), _format), Row(L.T("Частота"), _rate), _add, _note,
                new TextBlock { Text = OperatingSystem.IsWindows() ? "" : L.T("MP3, AAC и ALAC кодирует Windows — здесь доступны FLAC, WAV и AIFF."), FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap },
                _progress, _status,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _reveal, _stop, _start } },
            },
        };
        UpdateNote();
    }

    private static StackPanel Row(string label, Control control) => new()
    {
        Orientation = Orientation.Horizontal, Spacing = 10,
        Children = { new TextBlock { Text = label, Width = 90, VerticalAlignment = VerticalAlignment.Center }, control },
    };

    private ConversionFormat Format => _formats[Math.Max(0, _format.SelectedIndex)];

    private void UpdateNote() => _note.Text = Format.KeepsTags()
        ? L.T("Название, исполнитель, альбом, BPM, тональность и обложка переносятся в новый файл. Исходные файлы не меняются.")
        : L.T("WAV и AIFF хранят только звук: теги и обложка в файл не попадут. Исходные файлы не меняются.");

    /// <summary>Имя без расширения: как у исходного файла (у трека CUE — номер, исполнитель и название).</summary>
    public static string BaseName(Track t)
    {
        if (t.IsCueTrack)
        {
            var number = t.TrackNumber is { } n ? $"{n:00} " : "";
            return number + string.Join(" - ", new[] { t.Artist, t.Title }.Where(s => !string.IsNullOrEmpty(s)));
        }
        return Path.GetFileNameWithoutExtension(t.FilePath);
    }

    public static string UniquePath(string folder, string name, string extension)
    {
        var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is ':' or '/' ? '-' : c));
        var candidate = Path.Combine(folder, $"{safe}.{extension}");
        for (var i = 2; File.Exists(candidate); i++) candidate = Path.Combine(folder, $"{safe} ({i}).{extension}");
        return candidate;
    }

    private bool _finished;

    private async Task StartAsync()
    {
        if (_finished) { Close(); return; }
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = L.T("Папка для новых файлов") });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } folder) return;
        _folder = folder;
        var format = Format;
        int? rate = _rate.SelectedIndex switch { 1 => 44100, 2 => 48000, _ => null };
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _start.IsEnabled = _format.IsEnabled = _rate.IsEnabled = _add.IsEnabled = false;
        _stop.IsVisible = _progress.IsVisible = true;
        var done = 0;
        var failures = new List<string>();
        foreach (var track in _tracks)
        {
            if (ct.IsCancellationRequested) break;
            var index = done + failures.Count;
            _status.Text = L.F("{0} из {1}: {2}", index + 1, _tracks.Count, track.Title);
            var destination = UniquePath(folder, BaseName(track), format.Extension());
            var progress = new Progress<double>(p => _progress.Value = (index + p) / _tracks.Count);
            try
            {
                await Task.Run(() => AudioConverter.Convert(track.AudioPath, track.CueStart, track.CueEnd, destination, format, rate, progress, ct), ct);
                done++;
                AppLog.Info($"Конвертировано: {track.FilePath} → {destination}");
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                failures.Add($"{track.Title}: {ex.Message}");
                AppLog.Error($"Конвертация не удалась: {track.FilePath}", ex);
            }
        }
        _stop.IsVisible = false;
        _reveal.IsVisible = done > 0;
        _progress.Value = 1;
        _status.Text = (ct.IsCancellationRequested ? L.T("Конвертация остановлена") + ". " : "") + L.F("Готово: {0} из {1}", done, _tracks.Count) +
                       (failures.Count > 0 ? "\n" + string.Join("\n", failures.Take(3)) : "");
        _status.Foreground = failures.Count > 0 ? Brushes.OrangeRed : null;
        _start.Content = L.T("Готово");
        _start.IsEnabled = true;
        _finished = true;
        if (done > 0 && _add.IsChecked == true) await _addToLibrary(folder);
    }

    private static void Reveal(string folder)
    {
        try
        {
            if (OperatingSystem.IsWindows()) System.Diagnostics.Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), [folder]);
            else if (OperatingSystem.IsMacOS()) System.Diagnostics.Process.Start("open", $"\"{folder}\"");
        }
        catch (Exception ex) { AppLog.Warn($"Папка не открыта: {ex.Message}"); }
    }
}
