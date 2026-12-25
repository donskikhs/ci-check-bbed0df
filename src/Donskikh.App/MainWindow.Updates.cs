using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>Обновления, «Отчёт о проблеме» и «Предложить улучшение» — как на Mac.</summary>
public partial class MainWindow
{
    private static readonly Lazy<HttpClient> Http = new(() => UpdateService.CreateClient());
    private static readonly Lazy<HttpClient> UpdateHttp = new(() => UpdateService.CreateClient(allowRedirects: false));
    private UpdateService? _updates;
    private UpdateWindow? _updateWindow;
    private string? _lastOfferedUpdate;
    private bool _afterCrash;

    /// <summary>Проверки и тесты (своя папка данных, снимок окна, демо) — без сети и без окон о вылете.</summary>
    private bool IsAutomatedRun =>
        _options.ScreenshotPath != null || _options.FillDemo != null || _options.RunSeconds != null || _options.UiTour != null ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DONSKIKH_DATA_DIR"));

    /// <summary>Запуск по сценарию (тесты, обход окон, снимок, демо, запуск на время) — не своя папка данных сама по себе.</summary>
    private bool IsScriptedRun =>
        _options.ScreenshotPath != null || _options.FillDemo != null || _options.RunSeconds != null || _options.UiTour != null;

    /// <summary>Дон подтверждён (или проверка не нужна): плеер можно слушать — открывать файлы, играть, клавиши.</summary>
    internal bool GateOpen => !TesterGate.RequiresDonor || Donor.IsConfirmed || IsAutomatedRun && !TesterGate.Strict;

    /// <summary>Завершается, когда дон подтверждён; до этого ключи запуска и переданные файлы ждут.</summary>
    private readonly TaskCompletionSource _gatePassed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal UpdateService Updates => _updates ??= new UpdateService(UpdateHttp.Value, UpdateService.Version, () => Donor);

    private UiWatchdog? _watchdog;

    private void SetupUpdates()
    {
        _watchdog = new UiWatchdog();
        ListenForOtherInstances();
        Closed += (_, _) => _watchdog?.Dispose();
        Closed += (_, _) => _updatesCancel.Cancel();
        _afterCrash = RunMarker.Begin(AppState.Directory);
        CrashInfo.LogOtherInstances();
        if (!IsAutomatedRun) _ = Task.Run(() => UpdateService.RemoveInstalledInstallers(UpdateService.Version));
        if (_afterCrash)
        {
            AppLog.Warn("Прошлый запуск завершился неожиданно");
            CrashInfo.LogWindowsCrashRecords();
        }
        Closed += (_, _) => RunMarker.End(AppState.Directory);
        _gatePassed.TrySetResult();
        if (IsAutomatedRun) return;
        ShowLaunchWindow();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += async (_, _) =>
        {
            timer.Interval = UpdateRules.CheckInterval;
            var result = await Updates.CheckAsync(userInitiated: false, cancel: _updatesCancel.Token);
            if (result is UpdateService.CheckResult.Available available && !_closing)
                ShowUpdate(available.Release, userInitiated: false);
        };
        Closed += (_, _) => timer.Stop();
        timer.Start();
    }

    /// <summary>
    /// Одно окно за запуск (как на Mac): ключ дона из ссылки или файла; иначе мягкое окно для неподтверждённых (один раз);
    /// отчёт после неожиданного завершения имеет приоритет над приветствием и благодарностью.
    /// </summary>
    private void ShowLaunchWindow()
    {
        if (_options.DonorLink is { } link && !_donorLinkHandled)
        {
            var accepted = AcceptDonorLink(link);
            DispatcherTimer.RunOnce(() => OpenDonor(DonorWindow.Mode.Confirm, acceptedFromLink: accepted), TimeSpan.FromSeconds(1));
            return;
        }
        if (_afterCrash)
        {
            DispatcherTimer.RunOnce(() =>
            {
                if (!_closing) OpenReport(idea: false, afterCrash: true);
            }, TimeSpan.FromSeconds(2));
            return;
        }
        if (Donor.RegisterWelcome())
        {
            DispatcherTimer.RunOnce(() => OpenDonor(DonorWindow.Mode.Welcome), TimeSpan.FromSeconds(2));
            return;
        }
        var state = AppState.Update(s => s with { LaunchCount = s.LaunchCount + 1 });
        if (AuthorChannel.ShouldPrompt(state.LaunchCount, state.AuthorPromptShown))
        {
            AppState.Update(s => s with { AuthorPromptShown = true });
            DispatcherTimer.RunOnce(() => _ = ShowAuthorChannelAsync(), TimeSpan.FromSeconds(2));
            return;
        }

    }

    /// <summary>
    /// Закрытая проверка для донов: без подтверждения дона плеер не открывается (окно ключа; «Выйти» или закрытие —
    /// выход). Подтверждение — один раз на компьютере, дальше окно не показывается.
    /// </summary>
    private bool _donorLinkHandled;

    /// <summary>
    /// Проверка дона до открытия медиатеки: подтверждён (или проверка не нужна) — дальше; ключ ссылкой или файлом при
    /// запуске — принимается; иначе окно ключа («Выйти» — выход). Тихое обновление (--update-now) проверяет ключ в службе обновлений.
    /// </summary>
    internal async Task<bool> PassDonorGateAsync()
    {
        if (GateOpen || _options.UpdateNow)
        {
            if (GateOpen) _gatePassed.TrySetResult();
            return true;
        }
        bool? fromLink = null;
        if (_options.DonorLink is { } l)
        {
            fromLink = AcceptDonorLink(l);
            _donorLinkHandled = true;
        }
        if (!Donor.IsConfirmed) await RunTesterGateAsync(fromLink);
        if (!Donor.IsConfirmed) return false;
        _gatePassed.TrySetResult();
        return true;
    }

    private async Task RunTesterGateAsync(bool? acceptedFromLink)
    {
        if (_closing) return;
        AppLog.Info("Тестовая версия: нужен ключ дона");
        var sender = new ReportSender(Http.Value);
        var window = new DonorWindow(Donor, DonorWindow.Mode.Tester, Http.Value,
            (contact, note) => sender.SendMessageAsync(ReportSender.KeyRequestText(UpdateService.Version, SystemSummary(), contact, note)),
            acceptedFromLink: acceptedFromLink);
        try { await window.ShowDialog(WindowOwner.Visible(this)); }
        catch (Exception ex) { AppLog.Error("Окно ключа дона не открылось — выход", ex); } // не пропускать без ключа
        if (Donor.IsConfirmed)
        {
            AppLog.Info("Тестовая версия: дон подтверждён");
            _gatePassed.TrySetResult();
            return;
        }
        AppLog.Info("Тестовая версия: без ключа дона — выход");
        _quitConfirmed = true;
        Close();
    }

    private void ShowUpdate(AppRelease release, bool userInitiated)
    {
        if (_closing || !userInitiated && _lastOfferedUpdate == release.Version) return;
        if (_updateWindow is { } existing)
        {
            if (userInitiated) existing.Activate();
            return;
        }
        // Mac 1.1.10: обновления — подтверждённым донам; остальным — «Версия X — для донов» (установленная работает всегда).
        if (!Donor.IsConfirmed)
        {
            OpenDonor(DonorWindow.Mode.Update, release.Version);
            return;
        }
        var window = new UpdateWindow(Updates, release);
        _updateWindow = window;
        _lastOfferedUpdate = release.Version;
        window.Closed += (_, _) => _updateWindow = null;
        window.InstallerStarted += () => Dispatcher.UIThread.Post(Close);
        window.Show(WindowOwner.Visible(this));
    }

    /// <summary>Идёт ручная проверка: повторные «Проверить обновления…» не множат запросы и окна (W6).</summary>
    private bool _manualCheckRunning;
    private readonly CancellationTokenSource _updatesCancel = new();

    internal async Task CheckForUpdatesAsync()
    {
        if (_manualCheckRunning) return;
        _manualCheckRunning = true;
        StatusText.Text = L.T("Проверка обновлений…");
        // Сервер после сна отвечает до минуты — через 10 с сказать, что ждём не зря.
        var slow = DispatcherTimer.RunOnce(() =>
        {
            if (_manualCheckRunning) StatusText.Text = L.T("Проверка обновлений… сервер просыпается, это бывает до минуты");
        }, TimeSpan.FromSeconds(10));
        UpdateService.CheckResult result;
        try { result = await Updates.CheckAsync(userInitiated: true, cancel: _updatesCancel.Token); }
        finally
        {
            slow.Dispose();
            _manualCheckRunning = false;
            StatusText.Text = "";
        }
        if (_closing) return;
        switch (result)
        {
            case UpdateService.CheckResult.Available a: ShowUpdate(a.Release, userInitiated: true); break;
            case UpdateService.CheckResult.AccessRequired:
                if (!Donor.IsConfirmed) OpenDonor(DonorWindow.Mode.Confirm);
                else await MessageWindow.Show(this, L.T("Обновления"), L.T("Сервер отклонил ключ дона для этого компьютера."));
                break;
            case UpdateService.CheckResult.ChannelUnavailable:
                await MessageWindow.Show(this, L.T("Обновления"), L.T("Сервер отвечает, но канал обновлений Windows ещё недоступен."));
                break;
            case UpdateService.CheckResult.Failed { Kind: UpdateService.FailureKind.Canceled }:
                break;
            case UpdateService.CheckResult.Failed f:
                await MessageWindow.Show(this, L.T("Обновления"), UpdateService.FailureText(f.Kind));
                break;
            default:
                await MessageWindow.Show(this, L.T("Обновления"), L.F("У вас последняя версия ({0}).", Updates.CurrentVersion));
                break;
        }
    }

    private void AddUpdatesMenu(ItemCollection menu)
    {
        var check = new MenuItem { Header = L.T("Проверить обновления…") };
        check.Click += async (_, _) => await CheckForUpdatesAsync();
        menu.Add(check);
        var state = AppState.Load();
        var updates = new MenuItem { Header = L.T("Обновления") };
        var automatic = new MenuItem { Header = L.T("Проверять обновления автоматически"), ToggleType = MenuItemToggleType.CheckBox, IsChecked = state.AutomaticChecks };
        automatic.Click += (_, _) => AppState.Update(s => s with { AutomaticChecks = !s.AutomaticChecks });
        updates.Items.Add(automatic);
        menu.Add(updates);
        menu.Add(new Separator());
        Add(menu, "reportProblem");
        var idea = new MenuItem { Header = L.T("Предложить улучшение…") };
        idea.Click += (_, _) => OpenReport(idea: true, afterCrash: false);
        menu.Add(idea);
    }

    internal ReportWindow OpenReport(bool idea, bool afterCrash)
    {
        var sender = new ReportSender(Http.Value);
        var window = new ReportWindow(idea, afterCrash, ReportTextAsync,
            (options, text) => sender.SendDocumentAsync(text, DiagnosticReport.FileName(),
                ReportSender.Caption(UpdateService.Version, SystemSummary(), options.Contact, options.Description, options.AfterCrash)),
            (text, contact) => sender.SendMessageAsync(ReportSender.IdeaText(UpdateService.Version, SystemSummary(), contact, text)));
        window.Show(WindowOwner.Visible(this));
        return window;
    }

    internal static string SystemSummary()
    {
        var memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0;
        var os = OperatingSystem.IsWindows() ? $"Windows {Environment.OSVersion.Version}" : RuntimeInformation.OSDescription;
        return $"{os} · {RuntimeInformation.OSArchitecture} · {L.F("память {0:0} ГБ", memory)}";
    }

    internal async Task<string> ReportTextAsync(DiagnosticReport.Options options)
    {
        var formats = string.Join(", ", _all.GroupBy(t => t.Format ?? "?").OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}"));
        var library = $"Треков: {_all.Count}, альбомов: {_all.Select(t => t.Album).Where(a => a != null).Distinct().Count()}, " +
                      $"исполнителей: {_all.Select(t => t.Artist).Where(a => a != null).Distinct().Count()}\n" +
                      $"Форматы: {(formats.Length == 0 ? "—" : formats)}\nПлейлистов: {_playlists.Count}";
        var settings = _player == null ? "—" :
            $"Автосведение: {JsonSerializer.Serialize(_player.Automix)}\nReplayGain: {JsonSerializer.Serialize(_player.ReplayGain)}\n" +
            $"Эквалайзер: {(_player.Equalizer.IsEnabled ? "включён" : "выключен")}\nГорячие клавиши: {_hotkeySettings.ToJson()}\n" +
            $"Обновления: {JsonSerializer.Serialize(AppState.Load() with { ReportLastSentAt = null })}";
        var output = $"Устройство вывода: {_player?.OutputDeviceName ?? "—"}\nПамять сейчас: {MemoryState.Read()?.Describe() ?? "—"}";
        var context = new DiagnosticReport.Context(UpdateService.Version, SystemSummary(),
            $"{L.Current} · система: {System.Globalization.CultureInfo.CurrentUICulture.Name}", output, library, settings,
            await Task.Run(() => DiagnosticReport.ReadLog(AppLog.FilePath)));
        return DiagnosticReport.Render(context, options);
    }
}
