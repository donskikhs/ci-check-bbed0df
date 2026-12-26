using Donskikh.Core;
using System.Text.Json;
using System.Text.Json.Serialization;
using Donskikh.Core.Models;

namespace Donskikh.App;

/// <summary>
/// Что среднему и мини-плееру нужно от главного окна: их настройки, восстановление режима при запуске,
/// медиатека для панели списка и действия с плейлистами (шаг 0.19.0 сверки с Mac).
/// </summary>
public partial class MainWindow
{
    internal const string PlayerModeSettingKey = "win.playerMode";
    internal const string CompactSettingKey = "win.compact";

    private CompactPrefs _compactPrefs = new();

    /// <summary>Настройки компактных окон (булавка, обложка, блоки меток).</summary>
    internal CompactPrefs CompactPrefs
    {
        get => _compactPrefs;
        set
        {
            _compactPrefs = value;
            _compactPrefsLoaded = true;
            var json = value.ToJson();
            _ = _library?.Run(r => r.SetSetting(CompactSettingKey, json));
        }
    }

    /// <summary>Режим окна из настройки: «medium», «mini» — компактные, остальное — полный плеер.</summary>
    internal static CompactMode? ParsePlayerMode(string? value) => value switch
    {
        "medium" => CompactMode.Medium,
        "mini" => CompactMode.Mini,
        _ => null,
    };

    /// <summary>
    /// При запуске — тот режим, в котором программу закрыли (как на Mac): средний или мини-плеер открывается сам.
    /// Настройки компактных окон читаются здесь же.
    /// </summary>
    private async Task RestorePlayerModeAsync()
    {
        if (_library == null) return;
        try
        {
            var mode = await _library.Run(r => r.Setting(PlayerModeSettingKey));
            if (ParsePlayerMode(mode) is { } compact && _compact == null && !_closing)
            {
                AppLog.Info($"Режим окна при запуске: {mode}");
                ShowCompact(compact);
            }
        }
        catch (Exception ex) { AppLog.Error("Режим окна не восстановлен", ex); }
    }

    private bool _compactPrefsLoaded;

    /// <summary>Настройки прочитаны: до этого писать их нельзя — затёрлись бы значениями по умолчанию.</summary>
    internal bool CompactPrefsLoaded => _compactPrefsLoaded;

    /// <summary>
    /// Настройки компактных окон — сразу после открытия медиатеки, до импорта и анализа: иначе окно, открытое в это
    /// время, записало бы поверх сохранённых настроек значения по умолчанию.
    /// </summary>
    private async Task LoadCompactPrefsAsync()
    {
        if (_library == null || _compactPrefsLoaded) return;
        try
        {
            var json = await _library.Run(r => r.Setting(CompactSettingKey));
            if (!_compactPrefsLoaded) _compactPrefs = CompactPrefs.Parse(json);
        }
        catch (Exception ex) { AppLog.Error("Настройки среднего плеера не прочитаны", ex); }
        _compactPrefsLoaded = true;
    }

    /// <summary>Программа закрывается (компактное окно закрывается вместе с ней, без возврата в полный плеер).</summary>
    internal bool IsShuttingDown => _closing;

    /// <summary>
    /// Крестик, Alt+F4 или «Выйти» в среднем и мини-плеере — закрыть программу (окно программы одно; режим запомнится
    /// и откроется при следующем запуске). Спрашивает, как главное окно, если вопрос не отключён.
    /// </summary>
    internal async Task QuitFromCompactAsync()
    {
        if (_askingQuit) return; // второй щелчок по крестику, пока открыт вопрос
        _askingQuit = true;
        try { await AskAndQuitAsync(); }
        finally { _askingQuit = false; }
    }

    private bool _askingQuit;

    private async Task AskAndQuitAsync()
    {
        if (!_quitConfirmed && UiSettings.Load().ConfirmQuit)
        {
            var playing = _player?.IsPlaying == true;
            var (close, suppress) = await MessageWindow.ShowWithOption(this, L.T("Закрыть DONSKIKH Media Player?"),
                playing ? L.T("Музыка остановится.") : L.T("Медиатека и очередь сохранятся."),
                L.T("Больше не спрашивать"), L.T("Закрыть"), L.T("Отмена"));
            if (suppress) (UiSettings.Load() with { ConfirmQuit = false }).Save();
            if (!close) { AppLog.Info("Выход отменён"); return; }
        }
        AppLog.Info("Выход из компактного плеера");
        _quitConfirmed = true;
        Close();
    }

    // ── Медиатека для панели списка ───────────────────────────────────────────

    /// <summary>Все треки медиатеки (новый список после каждого перечитывания).</summary>
    internal IReadOnlyList<Track> AllTracksForPanel => _all;

    /// <summary>По чему средний плеер видит, что список пора перечитать: сменились треки или правили плейлисты.</summary>
    internal (IReadOnlyList<Track> Tracks, int Playlists) ListsVersion => (_all, _playlistsTicket);

    /// <summary>Плейлисты медиатеки по порядку боковой панели.</summary>
    internal IReadOnlyList<Playlist> PlaylistsForPanel
    {
        get
        {
            if (ReferenceEquals(_panelOrderFor, _playlists)) return _panelOrder;
            // Обход дерева: вложенные — сразу за своим родителем (номера у каждого уровня свои, общий порядок их перемешивал).
            var children = _playlists.ToLookup(p => p.ParentId is { } parent && _playlists.Any(x => x.Id == parent) ? parent : (long?)null);
            var order = new List<Playlist>();
            void Walk(long? parent)
            {
                // Разделы DJ-программ — после своих плейлистов, как в боковой панели.
                foreach (var p in children[parent].OrderBy(p => parent == null && _djRoots.ContainsKey(p.Id)))
                {
                    order.Add(p);
                    Walk(p.Id);
                }
            }
            Walk(null);
            // Замкнутые друг на друга (испорченная база) обходом не находятся — в конец, чтобы не пропали.
            if (order.Count < _playlists.Count) order.AddRange(_playlists.Except(order).ToList());
            _panelOrderFor = _playlists;
            return _panelOrder = order;
        }
    }

    private IReadOnlyList<Playlist>? _panelOrderFor;
    private IReadOnlyList<Playlist> _panelOrder = [];

    /// <summary>В плейлисте есть свои записи (а не только у вложенных).</summary>
    internal bool HasOwnTracks(long id) => _playlists.FirstOrDefault(p => p.Id == id) is { IsSmart: false, TrackCount: > 0 };

    /// <summary>Пункты корня раздела DJ-программы; false — это обычный плейлист.</summary>
    internal bool AddDJRootItems(long id, Action<string, Action> add)
    {
        if (!_djRoots.TryGetValue(id, out var source)) return false;
        add(L.T("Синхронизировать снова"), () => _ = ResyncDJAsync(source));
        add(L.T("Убрать раздел…"), () => _ = RemoveDJSectionAsync(source));
        return true;
    }

    /// <summary>Строки списка (раздел медиатеки, папка, плейлист) — как их показывает таблица.</summary>
    internal async Task<IReadOnlyList<TrackRow>> RowsForPanelAsync(TrackSource source)
    {
        if (_library == null) return [];
        var all = _all;
        return await _library.Run(r => r.Rows(source, all));
    }

    internal Task CreatePlaylistFromPanelAsync() => CreatePlaylistAsync(null, []);
    internal Task RenamePlaylistFromPanelAsync(Playlist p) => RenamePlaylistAsync(p.Id, p.Name);
    internal Task DeletePlaylistFromPanelAsync(Playlist p) => DeletePlaylistAsync(p.Id, p.Name);
    internal Task MovePlaylistFromPanelAsync(long moved, long target) => MovePlaylistToAsync(moved, target);

    /// <summary>Соседи плейлиста по уровню — среди них его можно переставить.</summary>
    internal IReadOnlyList<long> PlaylistSiblings(long id) =>
        _playlists.FirstOrDefault(p => p.Id == id) is not { } own ? []
            : (SiblingPlaylists(PlaylistTree.ItemsSource as IEnumerable<SidebarNode>, id, id) ?? []).Where(p => !_djRoots.ContainsKey(p)).ToList();

    /// <summary>«Очистить плейлист…»: убрать все записи, сами треки остаются в медиатеке.</summary>
    internal async Task ClearPlaylistAsync(long id, string name, Avalonia.Controls.Window? owner = null)
    {
        if (_library == null || _playlists.FirstOrDefault(p => p.Id == id) is not { IsSmart: false }) return;
        var nested = CountNested(id);
        var text = nested > 0
            ? L.F("Убрать из «{0}» его собственные треки?\n\nВложенные плейлисты ({1}) останутся как есть. Треки останутся в медиатеке. Перед очисткой плеер сохранит резервную копию медиатеки.", name, nested)
            : L.F("Убрать все треки из плейлиста «{0}»?\n\nТреки останутся в медиатеке. Перед очисткой плеер сохранит резервную копию медиатеки.", name);
        if (!await MessageWindow.Show(owner ?? this, L.T("Очистить плейлист"), text, primary: L.T("Очистить"), secondary: L.T("Отмена"))) return;
        if (!await ProtectedChangeAsync(r => r.ReplacePlaylistEntries(id, []))) return;
        AppLog.Info($"Плейлист очищен: «{name}»");
    }

    internal Task ExportPlaylistFromPanelAsync(Playlist p) => ExportM3UAsync(p.Id, p.Name);

    /// <summary>Убрать записи из обычного плейлиста (Delete в панели списка).</summary>
    internal Task RemovePlaylistEntriesFromPanelAsync(IReadOnlyList<long> entryIds) =>
        entryIds.Count == 0 ? Task.CompletedTask : ChangePlaylistsAsync(r => r.RemovePlaylistEntries(entryIds.ToList()));

    /// <summary>Перетащили на кнопку плейлиста: добавить в конец. Ответ — что получилось, словами.</summary>
    internal async Task<string> AddToPlaylistFromPanelAsync(long playlistId, IReadOnlyList<long> ids)
    {
        await AddToPlaylistAsync(playlistId, ids);
        return StatusText.Text ?? "";
    }

    /// <summary>Добавить треки в обычный плейлист (контекстное меню панели).</summary>
    internal Task AppendToPlaylistFromPanelAsync(long playlistId, IReadOnlyList<Track> tracks) =>
        ChangePlaylistsAsync(r => r.AppendToPlaylist(playlistId, tracks.Select(t => t.Id).ToList()));
}

/// <summary>Настройки среднего и мини-плеера (хранятся в медиатеке, ключ <c>win.compact</c>).</summary>
public sealed record CompactPrefs
{
    public const string Hot = "hot", Loop = "loop", BeatJump = "jump", Saved = "saved";
    public static readonly string[] AllSections = [Hot, Loop, BeatJump, Saved];

    /// <summary>Средний плеер поверх всех окон.</summary>
    [JsonPropertyName("mediumOnTop")] public bool MediumOnTop { get; init; }
    /// <summary>Мини-плеер поверх всех окон (по умолчанию — да, как на Mac).</summary>
    [JsonPropertyName("miniOnTop")] public bool MiniOnTop { get; init; } = true;
    /// <summary>Обложка в среднем плеере скрыта — больше места под список.</summary>
    [JsonPropertyName("hideArtwork")] public bool HideArtwork { get; init; }
    /// <summary>Панель меток в среднем плеере.</summary>
    [JsonPropertyName("cuePads")] public bool ShowCuePads { get; init; } = true;
    /// <summary>Блоки панели меток (по умолчанию как на Mac: метки, петля, сохранённые петли).</summary>
    [JsonPropertyName("sections")] public string[] Sections { get; init; } = [Hot, Loop, Saved];

    /// <summary>Где стояло окно среднего плеера: x, y (точки экрана), ширина и высота; null — по центру.</summary>
    [JsonPropertyName("mediumPlace")] public double[]? MediumPlace { get; init; }
    /// <summary>Где стоял мини-плеер: x, y; null — правый верхний угол.</summary>
    [JsonPropertyName("miniPlace")] public double[]? MiniPlace { get; init; }
    /// <summary>В списке среднего плеера показывать исполнителя под названием.</summary>
    [JsonPropertyName("hideListArtist")] public bool HideListArtist { get; init; }

    /// <summary>Плейлисты, которые открывали в панели последними (новые впереди): их кнопки — над списком.</summary>
    [JsonPropertyName("recentPlaylists")] public long[] RecentPlaylists { get; init; } = [];
    public const int RecentLimit = 12;

    /// <summary>Плейлист открыли: он — первый среди недавних.</summary>
    public CompactPrefs WithRecent(long playlistId) => this with
    {
        RecentPlaylists = RecentPlaylists.Where(id => id != playlistId).Prepend(playlistId).Take(RecentLimit).ToArray(),
    };

    public bool Has(string section) => Sections.Contains(section);

    public CompactPrefs With(string section, bool on) => this with
    {
        Sections = AllSections.Where(s => s == section ? on : Has(s)).ToArray(),
    };

    public string ToJson() => JsonSerializer.Serialize(this);

    public static CompactPrefs Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            var prefs = JsonSerializer.Deserialize<CompactPrefs>(json) ?? new();
            // Испорченная запись («sections»: null) — блоки по умолчанию, а не падение.
            if (prefs.Sections == null) prefs = prefs with { Sections = new CompactPrefs().Sections };
            return prefs.RecentPlaylists == null ? prefs with { RecentPlaylists = [] } : prefs;
        }
        catch (JsonException) { return new(); }
    }
}
