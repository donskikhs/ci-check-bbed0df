using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Выключение, перезагрузка и выход из учётной записи Windows (как Mac 1.1.15, отчёт тестера 07.12: «прошлый запуск
/// завершился неожиданно» после каждого выключения). Windows спрашивает программу (WM_QUERYENDSESSION), а после ответа
/// (WM_ENDSESSION) может снять процесс в любой миг — поэтому всё, что делается при обычном закрытии, делается здесь
/// сразу и до конца: очередь и столбцы сохраняются, анализ останавливается, звук и медиатека закрываются, отметка
/// запуска снимается. Avalonia сама тоже закрывает окно — повторный вызов ничего не делает.
/// Установщик обновления (Restart Manager) приходит тем же путём с ENDSESSION_CLOSEAPP.
/// </summary>
public partial class MainWindow
{
    private const uint WmQueryEndSession = 0x0011;
    private const uint WmEndSession = 0x0016;
    private bool _sessionEnding;
    private bool _savedBeforeClose;
    private bool _closedRaised;
    private readonly CancellationTokenSource _closeScans = new();

    /// <summary>Сохранить всё перед закрытием (один раз).</summary>
    private void SaveBeforeClose()
    {
        if (_savedBeforeClose) return;
        _savedBeforeClose = true;
        _closing = true;
        // Сразу, до записи медиатеки: следующий запуск ждёт выхода, а не предлагает закрыть «зависший» (ревью 0.19.7).
        StopInstanceListener();
        _analysis?.Cancel();
        _quality?.Cancel();
        // Проверка папок держит базу (на 25 000 треков — дольше ожидания закрытия): прерывается, её изменения
        // откатываются (одна транзакция) — запись очереди не теряется за ней (аудит 08.12).
        _closeScans.Cancel();
        SaveState();
    }

    /// <summary>Очередь и столбцы — на диск; окно продолжает работать.</summary>
    private void SaveState()
    {
        try { SaveColumns(); } catch (Exception ex) { AppLog.Error("Столбцы не сохранены", ex); }
        try { _player?.SaveSnapshot(); } catch (Exception ex) { AppLog.Error("Очередь не сохранена", ex); }
    }

    /// <summary>Обработчики «окно закрыто» — ровно один раз (их может вызвать и выключение Windows, и само закрытие).</summary>
    protected override void OnClosed(EventArgs e)
    {
        if (_closedRaised) return;
        _closedRaised = true;
        base.OnClosed(e);
    }

    private IntPtr OnWindowsMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        try { HandleSessionMessage(msg, wParam != IntPtr.Zero, lParam); }
        catch (Exception ex) { AppLog.Error("Ошибка при завершении работы Windows", ex); }
        return IntPtr.Zero; // не перехватываем: Avalonia обрабатывает сообщения как обычно
    }

    /// <summary>
    /// WM_QUERYENDSESSION — только сохранить очередь и столбцы: завершение ещё можно отменить, плеер должен остаться
    /// рабочим (анализ, обновление строк, следующее обычное закрытие сохраняет заново). WM_ENDSESSION с «да» —
    /// закрыться до конца; с «нет» — завершение отменили, работаем дальше.
    /// </summary>
    internal void HandleSessionMessage(uint msg, bool ending, IntPtr lParam)
    {
        if (msg == WmQueryEndSession && !_sessionEnding)
        {
            _sessionEnding = true;
            AppLog.Info($"Windows завершает работу ({SessionEndReason(lParam)}) — сохраняю очередь");
            SaveState();
            BlockSessionEnd();
        }
        else if (msg == WmEndSession)
        {
            if (!ending)
            {
                if (_sessionEnding) AppLog.Info("Завершение работы Windows отменено — плеер продолжает работу");
                _sessionEnding = false;
                UnblockSessionEnd();
            }
            else EndForSession(SessionEndReason(lParam));
        }
    }

    internal const uint QueryEndSessionMessage = WmQueryEndSession, EndSessionMessage = WmEndSession;

    /// <summary>Закрывается ли окно (для проверок).</summary>
    internal bool IsClosing => _closing;

    /// <summary>Закрыться сразу и полностью: после возврата из WM_ENDSESSION Windows может снять процесс.</summary>
    internal void EndForSession(string reason)
    {
        if (_closedRaised) return;
        AppLog.Info($"Выход: Windows завершает работу ({reason})");
        StopInstanceListener();
        _quitConfirmed = true;
        _sessionEnding = true;
        HoldCloseForTrash(); // перенос заканчивает текущий файл; ждёт его FinishWork
        SaveBeforeClose();
        OnClosed(EventArgs.Empty);
    }

    /// <summary>Причина по флагам lParam WM_QUERYENDSESSION / WM_ENDSESSION.</summary>
    internal static string SessionEndReason(IntPtr lParam)
    {
        var flags = unchecked((uint)(long)lParam);
        if ((flags & 0x1) != 0) return "программа установки или обновления просит закрыть плеер";
        if ((flags & 0x80000000) != 0) return "выход из учётной записи";
        var reason = "выключение или перезагрузка";
        return (flags & 0x40000000) != 0 ? reason + ", срочно" : reason;
    }
}
