using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>Подтверждение дона, «Стать доном», донат и благодарность — как в Mac-версии (1.1.9–1.1.12).</summary>
public partial class MainWindow
{
    private static Mutex? _instanceMutex;
    private static bool _isFirst = true;

    /// <summary>Подтверждение дона этого компьютера (файл рядом с настройками; читается заново — его мог записать другой запуск).</summary>
    internal static DonorLicense Donor => new(Path.Combine(AppState.Directory, "donor.json"));

    /// <summary>Первый запущенный плеер (остальные — например, открытые ссылкой ключа дона — только передают ключ).</summary>
    internal static bool IsFirstInstance()
    {
        if (_instanceMutex != null) return _isFirst;
        try
        {
            _instanceMutex = new Mutex(true, InstanceName, out var created);
            _isFirst = created;
        }
        catch (Exception) { _isFirst = true; }
        return _isFirst;
    }

    private static string InstanceName => "DONSKIKH-Media-Player-" + Path.GetFileName(AppState.Directory);

    /// <summary>Сколько второй запуск ждёт ответа открытого плеера.</summary>
    internal static TimeSpan AnswerWait = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Прежний плеер закрывается: столько следующий запуск ждёт молча, потом показывает окно. Было 100 с — человек решал,
    /// что плеер не открывается, и снимал всё в диспетчере задач (отчёт e3e198).
    /// </summary>
    internal static readonly TimeSpan QuietClosingWait = TimeSpan.FromSeconds(10);
    /// <summary>Столько окно ждёт закрывающийся плеер, прежде чем разрешить закрыть его принудительно.</summary>
    internal static readonly TimeSpan PoliteClosingWait = TimeSpan.FromSeconds(15);

    /// <summary>Что ответил открытый плеер второму запуску.</summary>
    internal enum Answer { Shown, Silent, Closing }

    private static EventWaitHandle? _show, _shown, _closingMark;
    private static int _answerQueued;
    private static volatile bool _instanceClosing;

    /// <summary>Открытый плеер просит окно выйти вперёд (поток окна).</summary>
    internal static event Action? ShowRequested;

    /// <summary>
    /// Первый плеер слушает следующие запуски с самого начала — и во время запуска, и пока открыто окно дона: отвечает
    /// поток окна, значит, ответ означает «окно живо» (отчёт c2255b). Свой номер процесса — в файл: зависший плеер
    /// второй запуск закрывает только по нему, а не всех с тем же именем (ревью 0.19.7).
    /// </summary>
    internal static void StartInstanceListener()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            _show = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + "-show");
            _shown = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + "-shown");
            // Явная отметка «закрываюсь»: держится до конца процесса. По одному отсутствию «-show» не понять — его могут
            // держать открытым другие запуски (ревью 0.19.7).
            _closingMark = new EventWaitHandle(false, EventResetMode.ManualReset, InstanceName + "-closing");
            _closingMark.Reset(); // осталась от прежнего плеера, который ещё не вышел до конца, — теперь открыт этот
        }
        catch (Exception) { return; }
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            Directory.CreateDirectory(AppState.Directory);
            File.WriteAllText(InstanceFile, $"{self.Id};{self.StartTime.ToUniversalTime().Ticks}");
        }
        catch (Exception ex) { AppLog.Warn($"Номер процесса не записан: {ex.Message}"); }
        var show = _show;
        var thread = new Thread(() =>
        {
            try
            {
                while (!_instanceClosing && show.WaitOne())
                {
                    if (_instanceClosing) break;
                    // Окно висит — новых ответов в его очередь не копить: ожив, оно ответило бы всем сразу, и следующий
                    // настоящий «не отвечает» получил бы старый ответ (ревью 0.19.7).
                    if (Interlocked.Exchange(ref _answerQueued, 1) == 1) continue;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        Volatile.Write(ref _answerQueued, 0);
                        if (_instanceClosing) return;
                        try { _shown?.Set(); } catch (ObjectDisposedException) { }
                        ShowRequested?.Invoke();
                    }, Avalonia.Threading.DispatcherPriority.Send);
                }
            }
            catch (ObjectDisposedException) { } // выход
        }) { IsBackground = true, Name = "DONSKIKH instance" };
        thread.Start();
    }

    /// <summary>
    /// Плеер закрывается: следующие запуски его больше не будят, а ждут, пока он допишет своё (до 100 с), и открываются
    /// сами — а не предлагают закрыть «зависший» посреди записи медиатеки (ревью 0.19.7).
    /// </summary>
    internal static void StopInstanceListener()
    {
        if (_instanceClosing) return;
        _instanceClosing = true;
        try { _closingMark?.Set(); } catch (ObjectDisposedException) { } // ручка не закрывается: отметка живёт до выхода процесса
        var (show, shown) = (_show, _shown);
        _show = _shown = null;
        try { show?.Set(); } catch (ObjectDisposedException) { }
        show?.Dispose();
        shown?.Dispose();
    }

    private static string InstanceFile => Path.Combine(AppState.Directory, "instance.pid");

    /// <summary>Второй запуск: передать файлы и разбудить открытый плеер.</summary>
    internal static Answer SignalFirstInstanceAfterHandOff(StartupOptions options)
    {
        if (options.Paths.Count > 0) HandOffPaths(options.Paths);
        return SignalFirstInstance();
    }

    /// <summary>
    /// Попросить уже открытый плеер выйти вперёд. Сигнал повторяется, пока нет ответа: событие с автосбросом склеивает
    /// сигналы нескольких запусков разом (три файла из Проводника), и каждый ждёт своего ответа.
    /// </summary>
    internal static Answer SignalFirstInstance(TimeSpan? wait = null)
    {
        if (!OperatingSystem.IsWindows()) return Answer.Shown; // именованные события — только в Windows (на Mac программа и так одна)
        try
        {
            if (OtherInstanceClosing() || !EventWaitHandle.TryOpenExisting(InstanceName + "-show", out var show)) return Answer.Closing;
            using (show)
            {
                if (!EventWaitHandle.TryOpenExisting(InstanceName + "-shown", out var shown)) { show.Set(); return Answer.Shown; } // плеер до 0.19.7
                using (shown)
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var limit = wait ?? AnswerWait;
                    while (watch.Elapsed < limit)
                    {
                        show.Set();
                        if (shown.WaitOne(300)) return Answer.Shown;
                    }
                    return Answer.Silent;
                }
            }
        }
        catch (Exception ex) { AppLog.Warn($"Открытый плеер не получил сигнал: {ex.Message}"); return Answer.Shown; }
    }

    /// <summary>Открытый плеер поставил отметку «закрываюсь».</summary>
    internal static bool OtherInstanceClosing()
    {
        if (!OperatingSystem.IsWindows() || !EventWaitHandle.TryOpenExisting(InstanceName + "-closing", out var mark)) return false;
        using (mark) return mark.WaitOne(0);
    }

    /// <summary>
    /// Открытый плеер закрывается — дождаться его выхода и стать первым. false — не дождались или первым стал другой
    /// запуск (тогда этот — второй, как обычно). Ждёт кусками: запусков во время выхода может быть несколько (ревью 0.19.7).
    /// </summary>
    internal enum Wait { Acquired, OtherFirst, TimedOut }

    internal static Wait WaitForClosingInstance(TimeSpan limit)
    {
        if (_instanceMutex == null) return Wait.TimedOut;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var acquired = false;
        while (!acquired && watch.Elapsed < limit)
        {
            try { if (acquired = _instanceMutex.WaitOne(500)) break; }
            catch (AbandonedMutexException) { acquired = true; break; } // прежний вышел, не отпустив отметку, — она теперь наша
            if (OperatingSystem.IsWindows() && !OtherInstanceClosing() && EventWaitHandle.TryOpenExisting(InstanceName + "-show", out var other))
            {
                // Отметку взял другой запуск и уже слушает — этот второй.
                other.Dispose();
                return Wait.OtherFirst;
            }
        }
        if (!acquired) return Wait.TimedOut;
        _isFirst = true;
        return Wait.Acquired;
    }

    /// <summary>Окно выходит вперёд по просьбе следующего запуска и берёт переданные им файлы.</summary>
    private void ListenForOtherInstances()
    {
        void Show()
        {
            if (_closing) return;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            // До подтверждения дона файлы не берутся — останутся до следующего сигнала.
            if (GateOpen && TakeHandedOffPaths() is { Count: > 0 } paths) _ = OpenPathsAsync(paths);
        }
        ShowRequested += Show;
        Closed += (_, _) => { ShowRequested -= Show; StopInstanceListener(); };
    }

    /// <summary>
    /// Окно второго запуска, когда открытый плеер не отвечает: закрыть его и открыть плеер заново. Не закрылся и так —
    /// он застрял в драйвере (звуковой карты): помогает переподключить карту или перезагрузить компьютер. Ответил всё же,
    /// пока окно открыто, — окно закрывается само.
    /// </summary>
    internal static Window HungInstanceWindow()
    {
        var text = new TextBlock
        {
            Text = L.T("Открытый плеер не отвечает. Закрыть его и открыть плеер заново? Очередь и медиатека сохраняются по ходу работы."),
            TextWrapping = TextWrapping.Wrap, FontSize = 14,
        };
        var restart = new Button { Content = L.T("Закрыть и открыть заново"), IsDefault = true };
        var cancel = new Button { Content = L.T("Отмена"), IsCancel = true };
        var window = new Window
        {
            Title = "DONSKIKH Media Player", Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black,
            Content = new StackPanel
            {
                Margin = new Thickness(24), Spacing = 14,
                Children =
                {
                    text,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, restart } },
                },
            },
        };
        var acting = false;
        var actingByButton = false;
        void FinishRestart(bool closed)
        {
            if (closed)
            {
                AppLog.Info("Прежний плеер закрыт — открываю заново");
                // Своя ссылка на отметку «плеер открыт» держала бы её, и новый плеер счёл бы себя вторым.
                _instanceMutex?.Dispose();
                _instanceMutex = null;
                // Без аргументов: переданные файлы уже лежат в общем списке, новый плеер возьмёт их оттуда (иначе — дважды).
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false })?.Dispose(); }
                catch (Exception ex) { AppLog.Error("Плеер не открылся заново", ex); }
                window.Close();
                return;
            }
            text.Text = L.T("Плеер не закрывается: он застрял в драйвере (обычно звуковой карты). Отключите и снова подключите звуковую карту — или перезагрузите компьютер. Потом откройте плеер.");
            cancel.Content = L.T("Готово");
            cancel.IsEnabled = true;
        }
        var watching = new CancellationTokenSource();
        window.Closed += (_, _) => watching.Cancel();
        _ = Task.Run(async () =>
        {
            // Окно было занято долго (анализ, медленный диск) и ответило позже — тогда оно живо, закрывать нечего.
            while (!watching.IsCancellationRequested)
            {
                var answer = SignalFirstInstance(TimeSpan.FromSeconds(2));
                if (answer == Answer.Closing)
                {
                    // Ожил и закрывается сам — дать ему дописать и открыть плеер заново.
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (acting) return;
                        acting = true;
                        restart.IsEnabled = cancel.IsEnabled = false;
                        text.Text = L.T("Плеер закрывается — подождите, он сохраняет свою работу…");
                    });
                    if (Volatile.Read(ref actingByButton)) return;
                    var exited = WaitForInstanceExit(PoliteClosingWait);
                    if (!exited)
                    {
                        // Застрял на выходе (драйвер) или очень долго пишет: решает человек, а если выйдет сам — открыться.
                        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            AppLog.Warn("Прежний плеер закрывается слишком долго — предлагаю закрыть его принудительно");
                            acting = false;
                            restart.IsEnabled = cancel.IsEnabled = true;
                            text.Text = L.T("Плеер закрывается дольше обычного: он сохраняет работу или застрял в драйвере. Подождите ещё — или закройте его и откройте заново.");
                        });
                        while (!exited && !watching.IsCancellationRequested) exited = WaitForInstanceExit(TimeSpan.FromMilliseconds(500));
                        if (!exited) return; // нажали кнопку или закрыли окно
                    }
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (Volatile.Read(ref actingByButton) || watching.IsCancellationRequested) return;
                        acting = true;
                        FinishRestart(true);
                    });
                    return;
                }
                if (answer == Answer.Shown)
                {
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (acting) return;
                        AppLog.Info("Открытый плеер ответил — второй запуск закрыт");
                        window.Close();
                    });
                    return;
                }
                try { await Task.Delay(1000, watching.Token); } catch (OperationCanceledException) { return; }
            }
        });
        cancel.Click += (_, _) => window.Close();
        restart.Click += async (_, _) =>
        {
            if (acting) return;
            acting = true;
            Volatile.Write(ref actingByButton, true);
            watching.Cancel();
            restart.IsEnabled = cancel.IsEnabled = false;
            text.Text = L.T("Закрываю зависший плеер…");
            var outcome = await Task.Run(CloseHungInstance);
            if (outcome == Kill.Alive)
            {
                AppLog.Info("Открытый плеер ожил — не закрываю");
                window.Close();
                return;
            }
            if (outcome == Kill.NotFound)
            {
                text.Text = L.T("Не удалось найти зависший плеер. Закройте его в диспетчере задач и откройте плеер снова.");
                cancel.Content = L.T("Готово");
                cancel.IsEnabled = true;
                return;
            }
            FinishRestart(outcome == Kill.Yes);
        };
        return window;
    }

    /// <summary>
    /// Закрыть открытый плеер — только тот, чей номер записан в папке данных, в этом же сеансе Windows и с тем же временем
    /// запуска (номер мог достаться другой программе). true — закрыт; false — не закрылся; null — не найден.
    /// </summary>
    /// <summary>Чем кончилось закрытие зависшего плеера.</summary>
    internal enum Kill { Yes, Stuck, NotFound, Alive }

    /// <summary>
    /// Плеер из записанного номера — если номер и сейчас его: тот же файл программы, этот сеанс Windows, то же время
    /// запуска (номер мог достаться другой программе). null — его нет.
    /// </summary>
    /// <param name="gone">Номер прочитан, и такого процесса уже нет. false вместе с null — номер не прочитан или чужой: вышел ли плеер, неизвестно.</param>
    private static System.Diagnostics.Process? RecordedInstance(out bool gone)
    {
        gone = false;
        try
        {
            var parts = File.ReadAllText(InstanceFile).Split(';');
            var pid = int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
            var started = long.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            var other = System.Diagnostics.Process.GetProcessById(pid);
            if (other.Id != self.Id && other.ProcessName == self.ProcessName && other.SessionId == self.SessionId
                && Math.Abs(other.StartTime.ToUniversalTime().Ticks - started) <= TimeSpan.TicksPerSecond)
                return other;
            AppLog.Warn($"Зависший плеер: номер {pid} принадлежит другому процессу — не закрываю");
            other.Dispose();
        }
        catch (ArgumentException) { gone = true; } // уже вышел
        catch (Exception ex) { AppLog.Warn($"Зависший плеер не найден: {ex.Message}"); }
        return null;
    }

    /// <summary>Дождаться выхода плеера из записанного номера (он закрывается сам).</summary>
    private static bool WaitForInstanceExit(TimeSpan limit)
    {
        using var other = RecordedInstance(out var gone);
        if (other != null) return other.WaitForExit(limit);
        if (gone) return true;
        // Кто закрывается, неизвестно — ждём, пока он снимет свою отметку, иначе новый плеер открывался бы по кругу.
        for (var until = DateTime.UtcNow + limit; ; Thread.Sleep(200))
        {
            if (!OtherInstanceClosing()) return true;
            if (DateTime.UtcNow >= until) return false;
        }
    }

    /// <summary>
    /// Закрыть открытый плеер — только тот, чей номер записан, и только если он и сейчас молчит: перед закрытием ещё раз
    /// спросить (ожил или вышел и открылся новый — не трогать, ревью 0.19.7). Закрывается сам — ещё 5 с.
    /// </summary>
    internal static Kill CloseHungInstance()
    {
        using var other = RecordedInstance(out var gone);
        if (other == null) return gone && OtherInstanceClosing() ? Kill.Yes : Kill.NotFound;
        if (OtherInstanceClosing())
        {
            AppLog.Info($"Плеер (#{other.Id}) закрывается сам — жду его выхода");
            if (other.WaitForExit(5_000)) return Kill.Yes; // окно уже ждало его (PoliteClosingWait)
        }
        else if (SignalFirstInstance(TimeSpan.FromSeconds(1)) == Answer.Shown) return Kill.Alive;
        try
        {
            AppLog.Warn($"Зависший плеер (#{other.Id}) закрывается из второго запуска");
            other.Kill();
            if (other.WaitForExit(15_000)) return Kill.Yes;
        }
        catch (InvalidOperationException) { return Kill.Yes; } // уже вышел
        catch (Exception ex) { AppLog.Warn($"Зависший плеер не закрыт: {ex.Message}"); return Kill.NotFound; }
        AppLog.Warn("Зависший плеер не закрылся за 15 с — застрял в драйвере");
        return Kill.Stuck;
    }

    private static bool AcceptDonorLink(string link)
    {
        var donor = Donor;
        return link.StartsWith("donskikh:", StringComparison.OrdinalIgnoreCase) ? donor.AcceptUrl(link) == true : donor.AcceptKeyFile(link);
    }

    /// <summary>Окно второго запуска: ключ принят (или нет) — итог; плеер уже открыт в другом окне.</summary>
    internal static Window DonorHandoffWindow(string link)
    {
        var accepted = AcceptDonorLink(link);
        var close = new Button { Content = L.T("Готово"), IsDefault = true, HorizontalAlignment = HorizontalAlignment.Center };
        var window = new Window
        {
            Title = "DONSKIKH Media Player", Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black,
            Content = new StackPanel
            {
                Margin = new Thickness(24), Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = accepted ? L.T("Спасибо! Вы — дон сообщества") : L.T("Ключ не подошёл. Напишите боту сообщества «ключ» — он пришлёт код."),
                        TextWrapping = TextWrapping.Wrap, FontSize = 15, FontWeight = FontWeight.SemiBold, TextAlignment = TextAlignment.Center,
                    },
                    close,
                },
            },
        };
        close.Click += (_, _) => window.Close();
        return window;
    }

    internal DonorWindow OpenDonor(DonorWindow.Mode mode, string version = "", bool? acceptedFromLink = null)
    {
        var sender = new ReportSender(Http.Value);
        var window = new DonorWindow(Donor, mode, Http.Value,
            (contact, note) => sender.SendMessageAsync(ReportSender.KeyRequestText(UpdateService.Version, SystemSummary(), contact, note)),
            version, acceptedFromLink);
        window.Show(WindowOwner.Visible(this));
        return window;
    }

    private void AddDonorMenu(ItemCollection menu)
    {
        var confirmed = Donor.IsConfirmed;
        var donor = new MenuItem { Header = confirmed ? L.T("Вы — дон сообщества") : L.T("Я дон — подтвердить…") };
        donor.Click += (_, _) => OpenDonor(DonorWindow.Mode.Confirm);
        menu.Add(donor);
        var donut = new MenuItem { Header = L.T("Стать доном (VK Donut)…") };
        donut.Click += (_, _) => _ = Launcher.LaunchUriAsync(new Uri(AuthorChannel.DonutUrl));
        menu.Add(donut);
        var donate = new MenuItem { Header = L.T("Поддержать автора донатом…") };
        donate.Click += (_, _) => _ = Launcher.LaunchUriAsync(new Uri(AuthorChannel.DonationUrl));
        menu.Add(donate);
    }

    /// <summary>Благодарность (один раз, на 3-м запуске) — как <c>AuthorChannelSheet</c> на Mac.</summary>
    private async Task ShowAuthorChannelAsync()
    {
        var text = L.T("Если плеер вам полезен, поддержите проект и подписывайтесь на канал автора.") + "\n\n" +
                   L.T("Если плеер оказался полезен, вы можете поддержать его развитие добровольным донатом.");
        var choice = await ChoiceWindow.Show(this, L.T("Спасибо, что используете DONSKIKH Media Player"), text,
            [L.T("Позже"), L.T("Открыть канал DONSKIKH"), L.T("Поддержать проект"), L.T("Стать доном")]);
        var url = choice switch { 1 => AuthorChannel.Url, 2 => AuthorChannel.DonationUrl, 3 => AuthorChannel.DonutUrl, _ => null };
        if (url != null) await Launcher.LaunchUriAsync(new Uri(url));
    }
}

/// <summary>Окно с несколькими кнопками; возвращает номер нажатой (−1 — закрыто).</summary>
public sealed class ChoiceWindow : Window
{
    private ChoiceWindow(string title, string text, IReadOnlyList<string> buttons)
    {
        Title = title;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush?)Application.Current?.FindResource("Surface") ?? Brushes.Black;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        for (var i = 0; i < buttons.Count; i++)
        {
            var index = i;
            var b = new Button { Content = buttons[i] };
            if (i > 0) b.Classes.Add("accent");
            b.Click += (_, _) => Close(index);
            row.Children.Add(b);
        }
        Content = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 14,
            Children =
            {
                new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
                new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Foreground = Brushes.Gray },
                row,
            },
        };
    }

    public static async Task<int> Show(Window owner, string title, string text, IReadOnlyList<string> buttons) =>
        await new ChoiceWindow(title, text, buttons).ShowDialog<int?>(WindowOwner.Visible(owner)) ?? -1;
}
