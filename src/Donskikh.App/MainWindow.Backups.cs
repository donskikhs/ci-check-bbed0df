using System.Diagnostics;
using Avalonia.Controls;
using Donskikh.Core;
using Donskikh.Core.Database;

namespace Donskikh.App;

/// <summary>Резервные копии медиатеки: защитная копия перед удалением, автокопия раз в сутки, восстановление.</summary>
public partial class MainWindow
{
    internal static void RevealPath(string path, bool isFolder = false) => Reveal(path, isFolder);

    /// <summary>
    /// Удаление из медиатеки — только после защитной копии, в одной операции очереди базы (между копией и удалением
    /// ничего не меняется). Копия не получилась — удаление не выполняется (как на Mac 1.1.9).
    /// </summary>
    private async Task<bool> ProtectedChangeAsync(Action<LibraryRepository> change)
    {
        if (_library == null) return false;
        try
        {
            await _library.Run(r =>
            {
                LibraryBackup.Create(r.Database, LibraryBackup.ProtectiveKind);
                change(r);
            });
        }
        catch (LibraryBackup.BackupException ex)
        {
            await MessageWindow.Show(this, L.T("Удаление отменено"), ex.Message + "\n\n" + L.T("Медиатека не изменилась."));
            return false;
        }
        await ReloadAsync();
        return true;
    }

    /// <summary>До открытия базы: восстановление, запланированное в прошлом запуске.</summary>
    private async Task ApplyPendingRestoreAsync(string path)
    {
        if (!LibraryBackup.HasPendingRestore(path)) return;
        try
        {
            if (LibraryBackup.ApplyPendingRestore(path) is { } source)
                StatusText.Text = L.F("Медиатека восстановлена из копии {0}.", Path.GetFileName(source));
        }
        catch (Exception ex) when (ex is LibraryBackup.BackupException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLog.Error("Восстановление медиатеки не выполнено", ex);
            await MessageWindow.Show(this, L.T("Восстановить медиатеку"), L.F("Восстановление не выполнено: {0}\n\nМедиатека осталась прежней.", ex.Message));
        }
    }

    private void StartAutoBackup()
    {
        if (_library == null || IsAutomatedRun) return;
        if (UiSettings.Load().AutoBackupInterval is not { } every) return; // «Автоматически: выключено»
        _ = _library.Run(r => LibraryBackup.CreateAutoIfDue(r.Database, interval: every));
    }

    /// <summary>
    /// Перезапуск программы (восстановление копии, смена языка): без вопроса «Закрыть?»; новый плеер ждёт выхода
    /// этого (<c>--restarted-from</c>), иначе он считал бы себя вторым запуском и закрывался.
    /// </summary>
    private void Restart()
    {
        if (Environment.ProcessPath is { } exe)
        {
            Closed += (_, _) =>
            {
                var start = new ProcessStartInfo(exe) { UseShellExecute = false };
                start.ArgumentList.Add("--restarted-from");
                start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                try { Process.Start(start); }
                catch (Exception ex) { AppLog.Error("Перезапуск не удался", ex); }
            };
        }
        _quitConfirmed = true;
        Close();
    }
}
