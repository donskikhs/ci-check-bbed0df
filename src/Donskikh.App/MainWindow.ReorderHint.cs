using Donskikh.Core;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Почему строки списка сейчас не переставить (Mac 1.1.18, отзыв 21.12.2026: в отсортированном плейлисте перенос строки молча
/// ничего не делал). Плеер объясняет причину и возвращает собственный порядок одной кнопкой.
/// </summary>
public partial class MainWindow
{
    internal TrackSource Source => _source;

    internal enum ReorderBlock { Sorted, Smart }

    /// <summary>null — переставлять можно или это не перестановка внутри открытого списка.</summary>
    internal ReorderBlock? ReorderBlockFor(TrackDrag? inside)
    {
        if (inside is not { QueueIndexes.Count: 0 } || !Equals(inside.From, _source)) return null;
        return _source switch
        {
            TrackSource.Playlist when IsSmartSource() => ReorderBlock.Smart,
            TrackSource.Playlist or TrackSource.Folder or TrackSource.Subfolder when !ShowsOwnOrder => ReorderBlock.Sorted,
            _ => null,
        };
    }

    /// <summary>Чуть сдвинули мышь и отпустили на том же месте — объяснять нечего. <paramref name="target"/> — строка под мышью, null — конец списка.</summary>
    internal bool IsDropOnOwnPlace(TrackDrag inside, TrackRow? target)
    {
        var rows = DisplayedRows();
        var moved = inside.EntryIds.ToHashSet();
        var tracks = inside.TrackIds.ToHashSet();
        var places = Enumerable.Range(0, rows.Count)
            .Where(i => rows[i].EntryId is { } e && moved.Count > 0 ? moved.Contains(e) : tracks.Contains(rows[i].Track.Id)).ToList();
        var at = target == null ? rows.Count : rows.IndexOf(target);
        return places.Count > 0 && places[^1] - places[0] == places.Count - 1 && at >= places[0] && at <= places[^1] + 1;
    }

    /// <summary>Подмена ответа в тестах: номер кнопки.</summary>
    internal Func<ReorderBlock, int>? ReorderAnswerForTest;

    internal async Task ExplainReorderBlockAsync(ReorderBlock block)
    {
        AppLog.Info($"Перестановка в списке невозможна: {block}");
        var title = L.T("Порядок треков сейчас не изменить");
        if (block == ReorderBlock.Smart)
        {
            if (ReorderAnswerForTest?.Invoke(block) == null)
                await ChoiceWindow.Show(this, title, L.T("Порядок в умном плейлисте определяют его правила. Чтобы расставить треки по-своему, добавьте их в обычный плейлист."),
                    [L.T("Понятно")]);
            return;
        }
        var source = _source;
        var answer = ReorderAnswerForTest?.Invoke(block) ?? await ChoiceWindow.Show(this, title,
            L.T("Список отсортирован или разделён по папкам на диске. Верните собственный порядок списка, и треки снова можно будет перетаскивать."),
            [L.T("Отмена"), source is TrackSource.Playlist ? L.T("Показать в порядке плейлиста") : L.T("Показать в своём порядке папки")]);
        if (answer == 1 && Equals(source, _source)) ShowOwnOrder();
    }
}
