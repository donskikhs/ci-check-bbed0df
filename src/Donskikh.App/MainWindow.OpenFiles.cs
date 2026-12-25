using Donskikh.Core;
using Donskikh.Core.Library;

namespace Donskikh.App;

/// <summary>
/// Открытие из Проводника — как на Mac (открыть файл в плеере): аудиофайлы добавляются в медиатеку и сразу играют,
/// папка — добавляется, плейлист — импортируется. Если плеер уже открыт, новый запуск передаёт пути ему (через файл
/// рядом с настройками и сигнал «покажись») и закрывается.
/// </summary>
public partial class MainWindow
{
    private static string HandoffFile => Path.Combine(AppState.Directory, "open-files.txt");

    /// <summary>Второй запуск: дописать пути для открытого плеера.</summary>
    internal static void HandOffPaths(IReadOnlyList<string> paths)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                Directory.CreateDirectory(AppState.Directory);
                using var stream = new FileStream(HandoffFile, FileMode.Append, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(stream);
                foreach (var p in paths) writer.WriteLine(p);
                AppLog.Info($"Открытому плееру переданы пути: {paths.Count}");
                return;
            }
            catch (IOException) { Thread.Sleep(50); } // одновременно открыли несколько файлов — по очереди
        }
    }

    /// <summary>Первый плеер: забрать переданные пути (файл удаляется).</summary>
    internal static IReadOnlyList<string> TakeHandedOffPaths()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (!File.Exists(HandoffFile)) return [];
                using var stream = new FileStream(HandoffFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                using var reader = new StreamReader(stream);
                var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                stream.SetLength(0);
                return lines.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (IOException) { Thread.Sleep(50); }
        }
        return [];
    }

    /// <summary>Открыть файлы и папки: добавить в медиатеку; аудиофайлы — играть с первого (остальные — следом).</summary>
    internal async Task OpenPathsAsync(IReadOnlyList<string> paths)
    {
        if (_library == null || paths.Count == 0) return;
        AppLog.Info($"Открыто из Проводника: {paths.Count}");
        var ids = await ImportDroppedAsync(paths);
        if (ids.Count == 0 || _player == null) return;
        // Плейлист «Открытые из Проводника» (Mac 1.1.12, как в AIMP): за запуск открытые файлы собираются в одном
        // списке, очередь играет его с только что открытого — прежние не пропадают.
        var startsSession = !_openedThisRun;
        _openedThisRun = true;
        var result = await _library.Run(r => r.RecordOpened(ids, L.T("Открытые из Проводника"), startsSession));
        await ReloadAsync();
        var byId = _all.ToDictionary(t => t.Id);
        var list = result.Entries.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        var start = list.FindIndex(t => t.Id == ids[0]);
        if (start >= 0) _player.PlayList(list, start);
        AppLog.Info($"«Открытые из Проводника»: {list.Count} треков{(result.WasEditedByUser ? ", список правили вручную" : "")}");
    }

    private bool _openedThisRun;
}
