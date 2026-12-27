using System.Globalization;
using Donskikh.Core.Models;

namespace Donskikh.Core.Player;

public enum RepeatMode { Off, All, One }

public static class RepeatModeExtensions
{
    public static RepeatMode Next(this RepeatMode mode) => mode switch
    {
        RepeatMode.Off => RepeatMode.All,
        RepeatMode.All => RepeatMode.One,
        _ => RepeatMode.Off,
    };

    public static string Title(this RepeatMode mode) => mode switch
    {
        RepeatMode.Off => Localizer.T("Повтор выключен"),
        RepeatMode.All => Localizer.T("Повторять все"),
        _ => Localizer.T("Повторять трек"),
    };

    public static string Key(this RepeatMode mode) => mode switch
    {
        RepeatMode.Off => "off",
        RepeatMode.All => "all",
        _ => "one",
    };

    public static RepeatMode Parse(string? value) => value switch
    {
        "all" => RepeatMode.All,
        "one" => RepeatMode.One,
        _ => RepeatMode.Off,
    };
}

/// <summary>Сохраняемое состояние очереди — восстанавливается после перезапуска (формат как на Mac).</summary>
public sealed record PlaybackSnapshot(IReadOnlyList<long> TrackIds, int? CurrentIndex, double Position, bool EditedByHand = false,
    long? PlaylistId = null)
{
    public string Serialize() => string.Join(';',
        string.Join(',', TrackIds.Select(id => id.ToString(CultureInfo.InvariantCulture))),
        CurrentIndex?.ToString(CultureInfo.InvariantCulture) ?? "",
        Position.ToString("0.###", CultureInfo.InvariantCulture)) + (Tail is { Length: > 0 } tail ? ";" + tail : "");

    // «h» — очередь правили руками, «p12» — играет плейлист 12. Одним полем: прежние версии читают три или четыре.
    private string Tail => (EditedByHand ? "h" : "") + (PlaylistId is { } id ? "p" + id.ToString(CultureInfo.InvariantCulture) : "");

    public static PlaybackSnapshot? Parse(string? text)
    {
        var parts = text?.Split(';');
        if (parts is not { Length: 3 or 4 }) return null;
        var ids = parts[0].Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => long.TryParse(s, CultureInfo.InvariantCulture, out var id) ? id : -1).Where(id => id > 0).ToList();
        int? index = int.TryParse(parts[1], CultureInfo.InvariantCulture, out var i) ? i : null;
        var position = double.TryParse(parts[2], CultureInfo.InvariantCulture, out var p) ? Math.Max(0, p) : 0;
        var tail = parts.Length == 4 ? parts[3] : "";
        var byHand = tail.StartsWith('h');
        long? playlist = tail[(byHand ? 1 : 0)..] is ['p', .. var digits] && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : null;
        return new PlaybackSnapshot(ids, index, position, byHand, playlist);
    }
}

/// <summary>
/// Очередь воспроизведения — перенос <c>PlaybackQueue.swift</c>: перемешивание кругом без повторов,
/// повтор всего списка и одного трека, вставка («Играть следующим»), перестановка и удаление строк
/// без смены играющего трека. Без окна и без звука — проверяется тестами.
/// </summary>
public sealed class PlaybackQueue(Random? random = null)
{
    private readonly Random _random = random ?? Random.Shared;
    private List<Track> _tracks = [];
    private List<int> _shuffleOrder = [];
    private bool _shuffle;

    public IReadOnlyList<Track> Tracks => _tracks;
    public int? CurrentIndex { get; private set; }
    public RepeatMode Repeat { get; set; }

    /// <summary>Номер очереди: растёт при каждой замене (<see cref="Replace"/>, <see cref="Clear"/>, <see cref="Restore"/>).
    /// По нему видно, что очередь та же, с которой связали источник (как <c>PlaybackQueue.epoch</c> на Mac).</summary>
    public int Epoch { get; private set; }

    /// <summary>Очередь правили вручную (вставка, «Играть следующим», удаление, перестановка, «Выстроить») —
    /// она больше не идёт за порядком своего плейлиста или папки (Mac 1.1.13, <c>isDetachedFromSource</c>).</summary>
    public bool IsDetachedFromSource { get; private set; }

    /// <summary>Порядок собран руками, а не взят из списка: такая очередь ни к какому плейлисту сама не привязывается, даже
    /// если её сохранили плейлистом и правят его для другого вечера. Помнится и после перезапуска.</summary>
    public bool IsEditedByHand { get; private set; }

    /// <summary>Плейлист, из которого запустили очередь: его помечают играющим, и в него ставит треки «Поставить после играющего».
    /// Не меняется от ручной правки очереди и помнится после перезапуска; другая очередь — другой плейлист или никакого.</summary>
    public long? PlaylistId { get; private set; }

    private void DetachByHand() => IsDetachedFromSource = IsEditedByHand = true;

    public bool IsShuffleEnabled
    {
        get => _shuffle;
        set
        {
            if (_shuffle == value) return;
            _shuffle = value;
            RebuildShuffleOrder();
        }
    }

    public Track? CurrentTrack => CurrentIndex is { } i && i >= 0 && i < _tracks.Count ? _tracks[i] : null;

    /// <summary>Что дальше (без учёта перемешивания) — для списка «Далее в очереди».</summary>
    public IEnumerable<Track> UpNext => CurrentIndex is { } i ? _tracks.Skip(i + 1) : _tracks;

    /// <summary>Что прозвучит дальше по порядку воспроизведения (с перемешиванием) — для показа.</summary>
    public IEnumerable<Track> UpNextInPlayOrder(int max = 50)
    {
        if (CurrentIndex is not { } current) return [];
        if (!_shuffle || _shuffleOrder.Count != _tracks.Count) return _tracks.Skip(current + 1).Take(max);
        var position = _shuffleOrder.IndexOf(current);
        return _shuffleOrder.Skip(position + 1).Take(max).Select(i => _tracks[i]);
    }

    // ── Изменение очереди ─────────────────────────────────────────────────────

    /// <summary>Заменяет очередь списком и делает текущим трек с индексом <paramref name="index"/>.</summary>
    public void Replace(IEnumerable<Track> tracks, int index, long? playlistId = null)
    {
        PlaylistId = playlistId;
        _tracks = tracks.ToList();
        CurrentIndex = index >= 0 && index < _tracks.Count ? index : (_tracks.Count == 0 ? null : 0);
        Epoch++;
        IsDetachedFromSource = IsEditedByHand = false;
        RebuildShuffleOrder();
    }

    public void Clear()
    {
        PlaylistId = null;
        Epoch++;
        IsDetachedFromSource = IsEditedByHand = false;
        _tracks = [];
        CurrentIndex = null;
        _shuffleOrder = [];
    }

    /// <summary>Делает текущим трек с индексом очереди.</summary>
    public void MoveTo(int index)
    {
        if (index < 0 || index >= _tracks.Count) return;
        // Перемешивание: трек, выбранный вручную вне очереди круга, ставится сразу за текущим —
        // иначе всё, что стояло в круге между ними, считалось бы сыгранным.
        if (_shuffle && _shuffleOrder.Count == _tracks.Count && CurrentIndex is { } current)
        {
            var cur = _shuffleOrder.IndexOf(current);
            var target = _shuffleOrder.IndexOf(index);
            // Переход из конца круга в начало нового — не «ручной выбор»: новый круг играет целиком.
            var newRound = cur == _shuffleOrder.Count - 1 && target == 0;
            if (cur >= 0 && target >= 0 && !newRound && (target > cur + 1 || target < cur - 1))
            {
                _shuffleOrder.RemoveAt(target);
                _shuffleOrder.Insert(_shuffleOrder.IndexOf(current) + 1, index);
            }
        }
        CurrentIndex = index;
    }

    /// <summary>Вставляет треки (по умолчанию в конец). «Играть следующим» — позиция сразу за текущим.</summary>
    public void Insert(IReadOnlyList<Track> tracks, int? offset = null)
    {
        if (tracks.Count == 0) return;
        DetachByHand();
        var position = Math.Clamp(offset ?? _tracks.Count, 0, _tracks.Count);
        var wasEmpty = CurrentIndex == null;
        if (wasEmpty) PlaylistId = null; // плейлист доиграл или удалён — это уже другая очередь
        _tracks.InsertRange(position, tracks);
        if (CurrentIndex is { } current && position <= current) CurrentIndex = current + tracks.Count;
        else if (CurrentIndex == null) CurrentIndex = position;
        if (wasEmpty) RebuildShuffleOrder();
        else
        {
            var count = tracks.Count;
            RemapShuffleOrder(i => i >= position ? i + count : i, Enumerable.Range(position, count).ToList());
        }
    }

    /// <summary>«Играть следующим»: треки сразу за текущим; при перемешивании — следующими по порядку.</summary>
    /// <param name="after">После какой строки: пока звучит переход, это уже вступающий трек, а не <see cref="CurrentIndex"/>.</param>
    public void PlayNext(IReadOnlyList<Track> tracks, bool byHand = true, int? after = null)
    {
        if (tracks.Count == 0) return;
        var link = (IsDetachedFromSource, IsEditedByHand);
        var anchor = AnchorOf(after);
        var position = anchor is { } c ? c + 1 : _tracks.Count;
        Insert(tracks, position);
        if (_shuffle && (anchor ?? CurrentIndex) is { } from && _shuffleOrder.Count == _tracks.Count)
        {
            // Новые треки — сразу за текущим в порядке перемешивания, в том порядке, как их выбрали.
            var added = Enumerable.Range(position, tracks.Count).ToList();
            _shuffleOrder.RemoveAll(added.Contains);
            _shuffleOrder.InsertRange(_shuffleOrder.IndexOf(from) + 1, added);
        }
        if (!byHand) (IsDetachedFromSource, IsEditedByHand) = link; // плеер вернул трек, доигравший после перехода
    }

    private int? AnchorOf(int? after) => after is { } a && a >= 0 && a < _tracks.Count ? a : CurrentIndex;

    /// <summary>
    /// Перенос под играющий трек в списке (Mac 1.1.15): треки играют следующими. Уже стоящие в очереди (сначала впереди,
    /// потом где угодно, кроме играющего) переставляются — копии не дублируются; остальных нет — добавляются. Если они и так следующие
    /// по порядку — ничего не меняется. false — очередь не изменилась.
    /// </summary>
    /// <param name="after">См. <see cref="PlayNext"/>.</param>
    public bool MakeNext(IReadOnlyList<Track> tracks, int? after = null)
    {
        if (tracks.Count == 0) return false;
        if (AnchorOf(after) is not { } anchor) { PlayNext(tracks); return true; }
        var upcoming = _shuffle && _shuffleOrder.Count == _tracks.Count && _shuffleOrder.IndexOf(anchor) is >= 0 and var at
            ? _shuffleOrder.Skip(at + 1).ToList()
            : Enumerable.Range(anchor + 1, _tracks.Count - anchor - 1).ToList();
        // Как на Mac (§98): впереди нет — берётся строка из любого места очереди (уже сыгранная), не копия.
        var wanted = tracks.Select(t => t.Id).ToHashSet();
        var ahead = upcoming.ToHashSet();
        var places = new Dictionary<long, Queue<int>>();
        foreach (var k in upcoming.Concat(Enumerable.Range(0, _tracks.Count).Where(k => !ahead.Contains(k))))
        {
            if (k == anchor || k == CurrentIndex || !wanted.Contains(_tracks[k].Id)) continue;
            if (!places.TryGetValue(_tracks[k].Id, out var rows)) places[_tracks[k].Id] = rows = new Queue<int>();
            rows.Enqueue(k);
        }
        var found = new List<int>();
        foreach (var track in tracks)
            if (places.TryGetValue(track.Id, out var rows) && rows.TryDequeue(out var row)) found.Add(row);
        if (found.Count == tracks.Count && found.SequenceEqual(upcoming.Take(tracks.Count))) return false;
        if (_shuffle && _shuffleOrder.Count == _tracks.Count && found.SequenceEqual(Enumerable.Range(anchor + 1, tracks.Count)))
        {
            // Очередь уже пошла за списком — сменить нужно только порядок перемешивания, и связь со списком цела.
            _shuffleOrder.RemoveAll(found.Contains);
            _shuffleOrder.InsertRange(_shuffleOrder.IndexOf(anchor) + 1, found);
            return true;
        }
        RemoveAt(found);
        PlayNext(tracks, after: anchor - found.Count(i => i < anchor));
        return true;
    }

    /// <summary>Убирает строки; играющий трек не убирается. true — что-то убрано.</summary>
    public bool RemoveAt(IEnumerable<int> offsets)
    {
        var valid = offsets.Where(i => i >= 0 && i < _tracks.Count && i != CurrentIndex).Distinct().OrderBy(i => i).ToList();
        if (valid.Count == 0) return false;
        DetachByHand();
        if (CurrentIndex is { } current) CurrentIndex = current - valid.Count(i => i < current);
        var set = valid.ToHashSet();
        _tracks = _tracks.Where((_, i) => !set.Contains(i)).ToList();
        RemapShuffleOrder(old => set.Contains(old) ? null : old - valid.Count(i => i < old));
        return true;
    }

    /// <summary>Убирает из очереди треки, удалённые из медиатеки (играющий остаётся).</summary>
    public void RemoveTracks(IReadOnlySet<long> ids)
    {
        if (ids.Count == 0) return;
        var link = (IsDetachedFromSource, IsEditedByHand);
        RemoveAt(_tracks.Select((t, i) => (t, i)).Where(x => ids.Contains(x.t.Id)).Select(x => x.i).ToList());
        (IsDetachedFromSource, IsEditedByHand) = link; // это не ручная правка: из плейлиста трек исчез тоже
    }

    /// <summary>Перестановка строк (перетаскивание); играющий трек остаётся текущим.</summary>
    public void Move(IReadOnlyCollection<int> source, int destination)
    {
        if (source.Count == 0) return;
        DetachByHand();
        var positions = Enumerable.Range(0, _tracks.Count).ToList();
        var moving = source.Where(i => i >= 0 && i < positions.Count).Distinct().OrderBy(i => i).ToList();
        var insertAt = destination - moving.Count(i => i < destination);
        positions.RemoveAll(moving.Contains);
        positions.InsertRange(Math.Clamp(insertAt, 0, positions.Count), moving);
        var current = CurrentIndex;
        _tracks = positions.Select(i => _tracks[i]).ToList();
        if (current is { } c) CurrentIndex = positions.IndexOf(c);
        var newIndexOf = new int[positions.Count];
        for (var n = 0; n < positions.Count; n++) newIndexOf[positions[n]] = n;
        RemapShuffleOrder(old => newIndexOf[old]);
    }

    /// <summary>
    /// Тот же набор треков в новом порядке (<paramref name="positions"/>[новое место] = старое место); играющий трек остаётся
    /// текущим и не прерывается. Источник очереди переставили (плейлист, свой порядок папки) — очередь идёт за ним
    /// (Mac 1.1.13, <c>reorder(positions:)</c>). Связь с источником не рвётся. false — порядок тот же или не подходит.
    /// </summary>
    public bool Reorder(IReadOnlyList<int> positions)
    {
        if (positions.Count != _tracks.Count || positions.Count == 0) return false;
        if (!positions.Order().SequenceEqual(Enumerable.Range(0, positions.Count))) return false;
        if (positions.Select((p, i) => p == i).All(same => same)) return false;
        var current = CurrentIndex;
        _tracks = positions.Select(i => _tracks[i]).ToList();
        var newIndexOf = new int[positions.Count];
        for (var n = 0; n < positions.Count; n++) newIndexOf[positions[n]] = n;
        if (current is { } c) CurrentIndex = newIndexOf[c];
        RemapShuffleOrder(old => newIndexOf[old]);
        return true;
    }

    /// <summary>
    /// Плейлист, из которого играет очередь, изменился как угодно (добавили, убрали, переставили) — очередь становится такой
    /// же, <paramref name="index"/> — место играющего трека в ней. Он не прерывается, связь с источником не рвётся.
    /// Отчёт 1d7b35: после первого добавления очередь жила отдельно, и новые треки пропускались. false — менять нечего.
    /// </summary>
    public bool FollowSource(IReadOnlyList<Track> tracks, int index)
    {
        if (CurrentTrack is not { } playing || index < 0 || index >= tracks.Count || tracks[index].Id != playing.Id) return false;
        if (index == CurrentIndex && tracks.Select(t => t.Id).SequenceEqual(_tracks.Select(t => t.Id))) return false;
        var places = new Dictionary<long, int>(tracks.Count);
        for (var i = 0; i < tracks.Count; i++) if (!places.TryAdd(tracks[i].Id, i)) return false; // в очереди из списка повторов нет
        var old = _tracks;
        var known = old.Select(t => t.Id).ToHashSet();
        _tracks = tracks.ToList();
        CurrentIndex = index;
        RemapShuffleOrder(i => places.TryGetValue(old[i].Id, out var at) ? at : null,
            Enumerable.Range(0, tracks.Count).Where(i => !known.Contains(tracks[i].Id)).ToList());
        return true;
    }

    /// <summary>Очередь — ровно этот плейлист (после перезапуска): снова идёт за ним. Собранная руками — нет.</summary>
    public bool Attach(IReadOnlyList<long> ids, long? playlistId = null)
    {
        if (IsEditedByHand || _tracks.Count < 2 || !_tracks.Select(t => t.Id).SequenceEqual(ids)) return false;
        IsDetachedFromSource = false;
        PlaylistId ??= playlistId; // очередь прежней версии: плейлист в снимке не записан
        return true;
    }

    /// <summary>
    /// Места очереди для нового порядка источника: <paramref name="oldIds"/> — треки очереди (каждый один раз),
    /// <paramref name="newIds"/> — тот же список после перестановки. null — состав другой или есть повторы
    /// (Mac <c>AppModel.queuePositions</c>).
    /// </summary>
    public static int[]? FollowPositions(IReadOnlyList<long> oldIds, IReadOnlyList<long> newIds)
    {
        if (oldIds.Count != newIds.Count) return null;
        var index = new Dictionary<long, int>(oldIds.Count);
        for (var i = 0; i < oldIds.Count; i++)
            if (!index.TryAdd(oldIds[i], i)) return null;
        var positions = new int[newIds.Count];
        for (var i = 0; i < newIds.Count; i++)
        {
            if (!index.Remove(newIds[i], out var at)) return null;
            positions[i] = at;
        }
        return positions;
    }

    /// <summary>Обновляет данные треков (избранное, рейтинг), не меняя порядок.</summary>
    public void Refresh(IReadOnlyDictionary<long, Track> updated)
    {
        if (updated.Count == 0 || !_tracks.Any(t => updated.ContainsKey(t.Id))) return;
        _tracks = _tracks.Select(t => updated.TryGetValue(t.Id, out var u) ? u : t).ToList();
    }

    // ── Навигация ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Индекс следующего трека. <paramref name="automatic"/> — трек доигран до конца: тогда «повтор трека»
    /// возвращает тот же индекс; при ручном переходе — не удерживает на месте.
    /// </summary>
    public int? NextIndex(bool automatic)
    {
        if (CurrentIndex is not { } current || _tracks.Count == 0) return null;
        if (automatic && Repeat == RepeatMode.One) return current;
        if (_shuffle)
        {
            if (_shuffleOrder.Count != _tracks.Count) RebuildShuffleOrder();
            var position = _shuffleOrder.IndexOf(current);
            if (position < 0) return _shuffleOrder.FirstOrDefault();
            if (position + 1 < _shuffleOrder.Count) return _shuffleOrder[position + 1];
            if (Repeat == RepeatMode.Off) return null;
            // Новый круг: доигранный трек — в конце нового порядка, остальные — перед ним все до одного
            // (раньше он оказывался в середине, и выбор первого трека «пропускал» стоявшие до него — как на Mac до 1.1.8).
            Reshuffle(excludingFirst: current);
            _shuffleOrder.Remove(current);
            _shuffleOrder.Add(current);
            return _shuffleOrder.Count > 1 ? _shuffleOrder[0] : current;
        }
        if (current + 1 < _tracks.Count) return current + 1;
        return Repeat == RepeatMode.Off ? null : 0;
    }

    /// <summary>
    /// Следующий трек при естественном окончании — без изменения очереди (для подготовки перехода без паузы).
    /// В конце перемешанного круга с повтором — null (новый круг ещё не перемешан).
    /// </summary>
    public int? PeekNextIndex()
    {
        if (CurrentIndex is not { } current || _tracks.Count == 0) return null;
        if (Repeat == RepeatMode.One) return current;
        if (_shuffle)
        {
            if (_shuffleOrder.Count != _tracks.Count) return null;
            var position = _shuffleOrder.IndexOf(current);
            return position >= 0 && position + 1 < _shuffleOrder.Count ? _shuffleOrder[position + 1] : null;
        }
        if (current + 1 < _tracks.Count) return current + 1;
        return Repeat == RepeatMode.Off ? null : 0;
    }

    public int? PreviousIndex()
    {
        if (CurrentIndex is not { } current || _tracks.Count == 0) return null;
        if (_shuffle)
        {
            if (_shuffleOrder.Count != _tracks.Count) RebuildShuffleOrder();
            var position = _shuffleOrder.IndexOf(current);
            if (position <= 0) return Repeat == RepeatMode.Off ? null : _shuffleOrder[^1];
            return _shuffleOrder[position - 1];
        }
        if (current > 0) return current - 1;
        return Repeat == RepeatMode.Off ? null : _tracks.Count - 1;
    }

    // ── Состояние ─────────────────────────────────────────────────────────────

    public PlaybackSnapshot Snapshot(double position) =>
        new(_tracks.Select(t => t.Id).ToList(), CurrentIndex, Math.Max(0, position), IsEditedByHand, PlaylistId);

    /// <summary>Восстановление из снимка; треков, которых уже нет в медиатеке, пропускаем.</summary>
    public void Restore(PlaybackSnapshot snapshot, IReadOnlyDictionary<long, Track> byId)
    {
        _tracks = snapshot.TrackIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        // Текущий ищется по позиции, а не по id: один трек может стоять в очереди дважды.
        if (snapshot.CurrentIndex is { } saved && saved >= 0 && saved < snapshot.TrackIds.Count && byId.ContainsKey(snapshot.TrackIds[saved]))
            CurrentIndex = snapshot.TrackIds.Take(saved).Count(byId.ContainsKey);
        else
            CurrentIndex = _tracks.Count == 0 ? null : 0;
        Epoch++;
        // После перезапуска связи с источником нет: очередь считается ручной, пока список не запустят заново.
        IsDetachedFromSource = true;
        IsEditedByHand = snapshot.EditedByHand;
        PlaylistId = _tracks.Count == 0 ? null : snapshot.PlaylistId;
        RebuildShuffleOrder();
    }

    // ── Внутреннее ────────────────────────────────────────────────────────────

    private void RebuildShuffleOrder()
    {
        if (!_shuffle || _tracks.Count == 0) { _shuffleOrder = []; return; }
        Reshuffle(excludingFirst: null);
        if (CurrentIndex is { } current && _shuffleOrder.IndexOf(current) is var p and >= 0)
            (_shuffleOrder[0], _shuffleOrder[p]) = (_shuffleOrder[p], _shuffleOrder[0]);
    }

    /// <summary>
    /// Переставляет треки после текущего в заданном порядке (<paramref name="order"/> — номера среди следующих, 0 — сразу
    /// за текущим). Играющий трек и всё до него не трогаются. Не перестановка — ничего не меняется (Mac 1.1.5).
    /// </summary>
    public void ReorderUpcoming(IReadOnlyList<int> order)
    {
        var start = (CurrentIndex ?? -1) + 1;
        var count = _tracks.Count - start;
        if (count <= 1 || order.Count != count || !order.Order().SequenceEqual(Enumerable.Range(0, count))) return;
        DetachByHand();
        var positions = Enumerable.Range(0, start).Concat(order.Select(o => start + o)).ToList();
        _tracks = positions.Select(p => _tracks[p]).ToList();
        var newIndexOf = new int[positions.Count];
        for (var n = 0; n < positions.Count; n++) newIndexOf[positions[n]] = n;
        RemapShuffleOrder(old => newIndexOf[old]);
    }

    /// <summary>
    /// Переносит порядок перемешивания на изменённую очередь, не начиная круг заново: сыгранные треки
    /// остаются сыгранными; новые ставятся в случайные места среди ещё не сыгранных.
    /// </summary>
    private void RemapShuffleOrder(Func<int, int?> map, IReadOnlyList<int>? added = null)
    {
        if (!_shuffle || _tracks.Count == 0) { _shuffleOrder = []; return; }
        var order = _shuffleOrder.Select(map).Where(i => i != null).Select(i => i!.Value).ToList();
        var addCount = added?.Count ?? 0;
        var position = CurrentIndex is { } current ? order.IndexOf(current) : -1;
        if (order.Count + addCount != _tracks.Count || position < 0)
        {
            RebuildShuffleOrder();
            return;
        }
        foreach (var index in added ?? [])
            order.Insert(_random.Next(position + 1, order.Count + 1), index);
        _shuffleOrder = order;
    }

    /// <summary>Новый случайный порядок. При повторе всего списка только что звучавший трек не ставится первым.</summary>
    private void Reshuffle(int? excludingFirst)
    {
        var order = Enumerable.Range(0, _tracks.Count).ToList();
        for (var i = order.Count - 1; i > 0; i--)
        {
            var j = _random.Next(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }
        if (excludingFirst is { } last && order.Count > 1 && order[0] == last)
        {
            var swap = _random.Next(1, order.Count);
            (order[0], order[swap]) = (order[swap], order[0]);
        }
        _shuffleOrder = order;
    }
}
