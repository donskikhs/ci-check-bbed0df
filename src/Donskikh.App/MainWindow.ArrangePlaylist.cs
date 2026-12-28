using Donskikh.Core;
using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.App;

/// <summary>
/// «Выстроить для сведения» — очередь и плейлист (отзыв тестера 28.12.2026: собрал новый плейлист, нажал кнопку в настройках —
/// «ничего не изменилось»: переставлялась только очередь, а почему список прежний, плеер не говорил).
/// Итог всегда словами: в главном окне, в среднем плеере и рядом с кнопкой в настройках.
/// </summary>
public partial class MainWindow
{
    private bool _arrangingPlaylist;
    /// <summary>Порядок записей до выстраивания: «Вернуть прежний порядок» до закрытия плеера.</summary>
    private readonly Dictionary<long, List<long>> _orderBeforeArrange = [];

    /// <summary>Сообщение — и в строку состояния главного окна, и в список среднего плеера.</summary>
    internal void Say(string text)
    {
        StatusText.Text = text;
        _compact?.Panel?.ShowNote(text);
    }

    /// <summary>«Выстроить очередь для сведения» — из меню очереди, строки меню и настроек автосведения. Возвращает итог словами.</summary>
    internal async Task<string> ArrangeQueueAsync()
    {
        if (_player == null) return "";
        StatusText.Text = L.T("Выстраиваю очередь для сведения…");
        var result = await _player.ArrangeQueueForMixAsync();
        var text = ArrangeText(result, L.F("Очередь выстроена для сведения: {0}", Plural(result.Count, "трек", "трека", "треков")),
            L.T("После играющего трека в очереди меньше двух треков — выстраивать нечего."));
        Say(text);
        return text;
    }

    /// <summary>Обычный плейлист (не умный и не корень раздела диджейской программы) можно выстроить.</summary>
    internal bool CanArrangePlaylist(long id) =>
        !_arrangingPlaylist && !_djRoots.ContainsKey(id) && _playlists.FirstOrDefault(p => p.Id == id) is { IsSmart: false };

    /// <summary>Плейлист, который открыт в окне на экране (средний плеер или главное окно).</summary>
    internal (long Id, string Name)? OpenPlaylist
    {
        get
        {
            var id = _compact is { Panel: { } panel } ? panel.Current.PlaylistId : (_source as TrackSource.Playlist)?.PlaylistId;
            return id is { } p && !_djRoots.ContainsKey(p) && _playlists.FirstOrDefault(x => x.Id == p) is { IsSmart: false } playlist
                ? (p, playlist.Name) : null;
        }
    }

    /// <summary>
    /// Переставить записи плейлиста так, чтобы соседи удачнее сводились. Плейлист играет — всё до играющего трека и он сам на месте,
    /// и очередь идёт за новым порядком. Вложенные плейлисты не трогаются.
    /// </summary>
    internal async Task<string> ArrangePlaylistAsync(long id)
    {
        if (_library == null || _player is not { } player || !CanArrangePlaylist(id)) return "";
        var name = _playlists.First(p => p.Id == id).Name;
        _arrangingPlaylist = true;
        ArrangeResult result;
        try { result = await ArrangeEntriesAsync(player, id); }
        catch (Exception ex)
        {
            AppLog.Error($"Плейлист не выстроен: «{name}»", ex);
            Say(ex.Message);
            return ex.Message;
        }
        finally { _arrangingPlaylist = false; }
        var text = ArrangeText(result, L.F("«{0}» выстроен для сведения: {1}", name, Plural(result.Count, "трек", "трека", "треков")),
            L.F("В «{0}» меньше двух треков, которые можно переставить.", name));
        if (result.Outcome == ArrangeOutcome.Arranged && _compact == null && _source is TrackSource.Playlist(var open) && open == id && !ShowsOwnOrder)
            text += " " + L.T("Сейчас список показан с сортировкой или поиском — новый порядок виден без них.");
        Say(text);
        AppLog.Info($"Выстроить плейлист «{name}»: {result}");
        return text;
    }

    private async Task<ArrangeResult> ArrangeEntriesAsync(PlayerController player, long id)
    {
        var source = new TrackSource.Playlist(id);
        var rows = await RowsForPanelAsync(source);
        var own = rows.Where(r => r.PlaylistId == id && r.EntryId != null).ToList();
        // Плейлист звучит: сыгранное и играющее остаётся на месте.
        var (epoch, current) = (player.QueueEpoch, player.NextAnchorIndex);
        var plays = player.QueuePlaylistId == id && !player.QueueIsEditedByHand && current != null;
        var kept = plays ? rows.Take(QueueFromList.PlaceOfPlaying(rows.Select(r => r.Track).ToList(), player.QueueTracks, current!.Value).After)
            .Count(r => r.PlaylistId == id) : 0;
        if (own.Count - kept < 2) return new(ArrangeOutcome.Nothing);
        // Играющая строка — начало пути; она не из своих записей (вложенный плейлист) — путь начинается свободно.
        var pinned = kept > 0;
        var from = pinned ? kept - 1 : 0;
        var (order, outcome, unknown) = await player.OrderForMixAsync(own.Skip(from).Select(r => r.Track).ToList(), pinned);
        if (order == null) return new(outcome, Unanalysed: unknown);
        if (plays && (player.QueueEpoch != epoch || player.NextAnchorIndex != current)) return new(ArrangeOutcome.Changed);
        var before = own.Select(r => r.EntryId!.Value).ToList();
        var after = before.Take(from).Concat(order.Select(i => before[from + i])).ToList();
        var done = false;
        await ChangePlaylistsAsync(r => done = r.SetPlaylistOrder(id, after, before));
        if (!done) return new(ArrangeOutcome.Changed);
        _orderBeforeArrange.TryAdd(id, before); // выстроили ещё раз — отмена возвращает к порядку автора
        return new(ArrangeOutcome.Arranged, own.Count - kept, unknown);
    }

    internal bool CanRestorePlaylistOrder(long id) => !_arrangingPlaylist && _orderBeforeArrange.ContainsKey(id);

    internal async Task RestorePlaylistOrderAsync(long id)
    {
        if (!_orderBeforeArrange.Remove(id, out var before)) return;
        var done = false;
        await ChangePlaylistsAsync(r => done = r.SetPlaylistOrder(id, before));
        Say(done ? L.T("Порядок плейлиста — как был.") : L.T("В плейлисте уже другие треки — прежний порядок не вернуть."));
    }

    /// <summary>Пункты «Выстроить плейлист для сведения» и «Вернуть прежний порядок» — одни для всех меню плейлиста.</summary>
    internal void AddArrangeItems(Action<string, Action, bool> add, long id)
    {
        if (_djRoots.ContainsKey(id) || _playlists.FirstOrDefault(p => p.Id == id) is not { IsSmart: false }) return;
        add(L.T("Выстроить плейлист для сведения"), () => _ = ArrangePlaylistAsync(id), CanArrangePlaylist(id));
        if (_orderBeforeArrange.ContainsKey(id)) add(L.T("Вернуть прежний порядок"), () => _ = RestorePlaylistOrderAsync(id), CanRestorePlaylistOrder(id));
    }

    private static string ArrangeText(ArrangeResult result, string arranged, string nothing)
    {
        var text = result.Outcome switch
        {
            ArrangeOutcome.Arranged => arranged,
            ArrangeOutcome.AlreadyBest => L.T("Порядок уже подходит для сведения — менять нечего."),
            ArrangeOutcome.NotAnalysed => L.T("Темп и тональность треков неизвестны — выстроить не по чему. Сначала проанализируйте треки."),
            ArrangeOutcome.Shuffled => L.T("Включено перемешивание — порядок очереди не действует. Выключите его и выстройте снова."),
            ArrangeOutcome.Changed => L.T("Список изменился, пока шёл расчёт, — порядок оставлен прежним."),
            _ => nothing,
        };
        return result is { Outcome: ArrangeOutcome.Arranged or ArrangeOutcome.AlreadyBest, Unanalysed: > 0 }
            ? $"{text} {L.F("Не проанализировано: {0} — после анализа порядок будет точнее.", result.Unanalysed)}" : text;
    }
}
