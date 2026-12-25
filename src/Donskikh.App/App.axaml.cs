using System.Globalization;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Donskikh.Core;
using Donskikh.Core.Library;

namespace Donskikh.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        UiSteps.BindToCurrentThread();
        // Язык и цветовая схема — до создания окон (строки и цвета берутся при построении окна).
        var ui = UiSettings.Load();
        L.Load(ui.Language);
        Core.Models.TrackNaming.UsesFileName = ui.TitlesFromFileName;
        ui.Theme.Apply(Resources);
        // Неожиданная ошибка в окне — в журнал, программа продолжает работать (как отчёт о сбое на Mac).
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            AppLog.Error("Необработанная ошибка в окне", e.Exception);
            AppLog.Error(e.Exception.ToString());
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Error($"Сбой программы: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Error("Ошибка фоновой задачи", e.Exception);
            e.SetObserved();
        };
        // Иконка у всех окон программы (у .exe — из ApplicationIcon).
        var iconStream = typeof(App).Assembly.GetManifestResourceStream("Donskikh.App.app.ico");
        if (iconStream != null)
        {
            var icon = new Avalonia.Controls.WindowIcon(iconStream);
            Avalonia.Controls.Window.WindowOpenedEvent.AddClassHandler<Avalonia.Controls.Window>((w, _) => w.Icon ??= icon);
        }
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var options = StartupOptions.Parse(desktop.Args ?? []);
            // Журнал — с самого начала (второй запуск медиатеку не открывает, но пишет, что сделал).
            AppLog.FilePath ??= Path.Combine(Path.GetDirectoryName(Core.Database.LibraryDatabase.DefaultPath())!, "Logs", "player.log");
            // Плеер уже открыт, а Windows передала ссылку или файл ключа дона новому запуску: ключ принимается здесь
            // (подтверждение — общий файл), показывается итог, второй плеер не открывается.
            // Сборка для тестеров: ключи проверок не дают второй плеер на ту же медиатеку (аудит 08.12).
            var automated = options.UpdateNow || !TesterGate.Strict
                && (options.ScreenshotPath != null || options.RunSeconds != null || options.FillDemo != null || options.UiTour != null);
            // Перезапуск: прежний плеер ещё дописывает своё и держит отметку «плеер открыт» — ждём его выхода,
            // иначе новый запуск посчитал бы себя вторым и закрылся (перезапуск не происходил).
            if (options.RestartedFrom is { } previous) WaitForExit(previous);
            var second = !automated && !MainWindow.IsFirstInstance();
            var answer = second ? MainWindow.SignalFirstInstanceAfterHandOff(options) : MainWindow.Answer.Shown;
            if (second && answer == MainWindow.Answer.Closing && options.DonorLink == null)
            {
                // Прежний плеер закрывается и дописывает своё — дождаться и открыться самим.
                AppLog.Info("Открытый плеер закрывается — жду его выхода");
                switch (MainWindow.WaitForClosingInstance(MainWindow.QuietClosingWait))
                {
                    case MainWindow.Wait.Acquired: second = false; break;
                    // Первым стал другой запуск — разбудить его, как обычно.
                    case MainWindow.Wait.OtherFirst: answer = MainWindow.SignalFirstInstance(); break;
                    // Выход прежнего не кончается (застрял в драйвере) — предложить закрыть его, а не молча выходить.
                    case MainWindow.Wait.TimedOut: answer = MainWindow.Answer.Silent; AppLog.Warn($"Прежний плеер не вышел за {MainWindow.QuietClosingWait.TotalSeconds:0} с — показываю окно"); break;
                }
            }
            if (!second && !automated) MainWindow.StartInstanceListener();
            if (second)
            {
                // Второй запуск (как на Mac — программа одна): открытый плеер выходит на передний план; ссылка или файл
                // ключа дона принимаются здесь и показывается итог; иначе этот запуск сразу закрывается.
                if (options.DonorLink is { } link) desktop.MainWindow = MainWindow.DonorHandoffWindow(link);
                else if (answer == MainWindow.Answer.Silent)
                {
                    AppLog.Warn("Открытый плеер не отвечает или долго закрывается — предлагаю закрыть его");
                    desktop.MainWindow = MainWindow.HungInstanceWindow();
                }
                else
                {
                    AppLog.Info("Плеер уже открыт — второй запуск закрыт");
                    // Не сразу: до запуска цикла окна это кончалось «Сбоем программы» (Dispatcher shut down, отчёт 5241f0),
                    // и второй процесс висел, пока Windows писала о нём отчёт.
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.Shutdown());
                }
            }
            else
                desktop.MainWindow = new MainWindow(options);
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static void WaitForExit(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            if (process.Id == self.Id || process.ProcessName != self.ProcessName) return; // номер занят не плеером — не ждём
            // Дольше, чем прежний ждёт важную работу (MainWindow.FinishWork, Program.Patience): иначе новый счёл бы себя вторым и закрылся.
            if (!process.WaitForExit(100_000)) AppLog.Warn($"Прежний плеер (#{pid}) не закрылся за 100 с");
        }
        catch (ArgumentException) { } // уже закрыт
        // Чужой номер (системный процесс, нет прав) — Win32Exception и прочее: не падать при запуске (аудит 08.12).
        catch (Exception ex) { AppLog.Warn($"Ожидание прежнего плеера (#{pid}): {ex.Message}"); }
    }
}

/// <summary>
/// Параметры запуска для проверок: <c>--import &lt;папка&gt;</c> — добавить папку после открытия медиатеки,
/// <c>--play</c> — включить первый трек, <c>--screenshot &lt;файл.png&gt;</c> — сохранить снимок окна
/// через 3 с и выйти (облачная проверка на Windows и проверка на Mac), <c>--fill-demo N</c> — заполнить
/// пустую тестовую медиатеку N демо-треками (проверка скорости), <c>--seek-end N</c> — перемотать играющий трек
/// за N секунд до конца (проверка автосведения без ожидания), <c>--record &lt;файл.wav&gt;</c> — записывать звук,
/// уходящий на устройство (Windows), <c>--run-seconds N</c> — проработать N с после начала игры и выйти,
/// <c>--automix &lt;режим[:тактов]&gt;</c> — включить автосведение (crossfade, beatmatch:8…) на этот запуск,
/// <c>--wait-analysis</c> — перед игрой дождаться анализа BPM и сетки (проверка бит-сведения),
/// <c>--update-now</c> — проверить обновление, скачать и тихо поставить (проверка обновления в облаке),
/// <c>--repeat-all</c> — повтор всей очереди на этот запуск (долгий прогон автосведения),
/// <c>--ui-tour &lt;папка&gt;</c> — обход окон со снимками и выход (навык player-check-windows).
/// </summary>
public sealed record StartupOptions(string? ImportFolder, bool Play, string? ScreenshotPath, int? FillDemo = null, double? SeekEnd = null,
    string? RecordPath = null, double? RunSeconds = null, string? AutomixMode = null, bool WaitAnalysis = false, bool UpdateNow = false,
    string? DonorLink = null, IReadOnlyList<string>? OpenPaths = null, bool RepeatAll = false, string? UiTour = null, int? RestartedFrom = null)
{
    /// <summary>Файлы и папки, открытые из Проводника (двойной щелчок, «Открыть с помощью», меню папки).</summary>
    public IReadOnlyList<string> Paths => OpenPaths ?? [];

    public static StartupOptions Parse(IReadOnlyList<string> args)
    {
        string? import = null, shot = null;
        int? demo = null;
        double? seekEnd = null, runSeconds = null;
        string? record = null, automix = null;
        var play = false;
        var waitAnalysis = false;
        var updateNow = false;
        var repeatAll = false;
        string? uiTour = null;
        string? donorLink = null;
        int? restartedFrom = null;
        var paths = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--import" when i + 1 < args.Count: import = args[++i]; break;
                case "--screenshot" when i + 1 < args.Count: shot = args[++i]; break;
                case "--play": play = true; break;
                case "--wait-analysis": waitAnalysis = true; break;
                case "--update-now": updateNow = true; break;
                case "--repeat-all": repeatAll = true; break;
                case "--ui-tour" when i + 1 < args.Count: uiTour = args[++i]; break;
                // Перезапуск (смена языка, восстановление копии): новый плеер ждёт, пока прежний закроется.
                case "--restarted-from" when i + 1 < args.Count && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out var pid): restartedFrom = pid; i++; break;
                // Подтверждение дона: ссылка donskikh://confirm?t=… со страницы скачивания или файл «Ключ дона».
                case var a when a.StartsWith("donskikh:", StringComparison.OrdinalIgnoreCase)
                                || a.EndsWith(".donskikhkey", StringComparison.OrdinalIgnoreCase): donorLink = a; break;
                case "--fill-demo" when i + 1 < args.Count && int.TryParse(args[i + 1], out var n): demo = n; i++; break;
                case "--record" when i + 1 < args.Count: record = args[++i]; break;
                case "--automix" when i + 1 < args.Count: automix = args[++i]; break;
                case "--run-seconds" when i + 1 < args.Count && double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var rs): runSeconds = rs; i++; break;
                case "--seek-end" when i + 1 < args.Count && double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var s): seekEnd = s; i++; break;
                case var a when !a.StartsWith("--") && IsOpenable(a): paths.Add(Path.GetFullPath(a)); break;
            }
        }
        // Ссылка donskikh:// или файл ключа приходят от браузера и Проводника: всё остальное в той же строке
        // запуска не исполняется — кавычка в ссылке не протащит проверочные ключи (--import, --record…) (аудит 01.12).
        if (donorLink != null) return new StartupOptions(null, false, null, DonorLink: donorLink);
        return new StartupOptions(import, play, shot, demo, seekEnd, record, runSeconds, automix, waitAnalysis, updateNow, donorLink, paths, repeatAll, uiTour, restartedFrom);
    }

    /// <summary>Что плеер открывает из Проводника: аудиофайл, папку, плейлист (M3U, DONSKIKH).</summary>
    public static bool IsOpenable(string path) =>
        !IsNetworkPath(path) && (Directory.Exists(path) || (File.Exists(path) && (AudioFormats.IsSupported(path)
            || Path.GetExtension(path).ToLowerInvariant() is ".m3u" or ".m3u8" or ".donskikhplaylist")));

    /// <summary>Сетевой путь (\\сервер\…): обращение к нему отдаёт чужому серверу вход Windows — не открываем сами.</summary>
    /// Пути устройства (<c>\\?\</c>, <c>\\.\</c>) — локальные, только если дальше буква диска (<c>\\?\C:\…</c>):
    /// <c>\\.\UNC\…</c>, <c>\\?\GLOBALROOT\Device\Mup\…</c> и прочие ведут на сервер (аудит 08.12).
    public static bool IsNetworkPath(string path) => OperatingSystem.IsWindows() && Donskikh.Core.NetworkPath.IsNetwork(path);
}

/// <summary>Цвет бейджа тональности по кругу Camelot (те же цвета, что на Mac).</summary>
public sealed class CamelotBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (Camelot.WheelColorFor(value as string) is not { } color) return Brushes.Transparent;
        var (r, g, b) = color.ToRgb();
        return new ImmutableSolidColorBrush(Color.FromRgb(r, g, b));
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
