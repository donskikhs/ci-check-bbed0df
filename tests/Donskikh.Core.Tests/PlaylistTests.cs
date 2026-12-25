using Donskikh.Core.Database;
using Donskikh.Core.Library;
using Donskikh.Core.Models;
using Donskikh.Core.Playlists;

namespace Donskikh.Core.Tests;

public sealed class PlaylistTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-pl-").FullName;
    private readonly LibraryDatabase _db;
    private readonly LibraryRepository _repo;
    private readonly List<Track> _tracks;

    public PlaylistTests()
    {
        _db = new LibraryDatabase(Path.Combine(_dir, "library.sqlite"));
        _repo = new LibraryRepository(_db);
        var now = LibraryRepository.Now();
        var data = new (string Title, string? Artist, string? Genre, double? Bpm, string? Key, int Year)[]
        {
            ("Ёлка", "Кино", "Рок", 120, "8A", 1988),
            ("Группа крови", "КИНО", "Рок", 128, "9A", 1988),
            ("Beyoncé Song", "Beyoncé", "Pop", 100, null, 2010),
            ("Deep_Track 100%", "DJ", "Deep House", 122, "8A", 2020),
            ("Без темпа", null, null, null, null, 2000),
        };
        foreach (var (i, d) in data.Index())
            _repo.UpsertTrack(new Track
            {
                FilePath = Path.Combine(_dir, $"{i}.mp3"), Title = d.Title, Artist = d.Artist, Genre = d.Genre, Bpm = d.Bpm,
                MusicalKey = d.Key, CamelotKey = d.Key, Year = d.Year, Duration = 200 + i, Format = "MP3", DateAdded = now,
            });
        _tracks = _repo.AllTracks().ToList();
    }

    public void Dispose()
    {
        _db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private List<string> Smart(params SmartRule[] rules) => Smart(new SmartPlaylistDefinition { Root = new SmartRuleGroup { Rules = [.. rules] } });

    private List<string> Smart(SmartPlaylistDefinition d) =>
        _repo.SmartTrackIds(d).Select(id => _tracks.Single(t => t.Id == id).Title).ToList();

    [Fact]
    public void TextRulesIgnoreCaseAndDiacriticsLikeMac()
    {
        Assert.Equal(["Ёлка", "Группа крови"], Smart(new SmartRule { Field = SmartField.Artist, Operator = SmartOperator.EqualTo, Value = "кино" }));
        Assert.Equal(["Ёлка"], Smart(new SmartRule { Field = SmartField.Title, Operator = SmartOperator.Contains, Value = "елк" }));
        Assert.Equal(["Beyoncé Song"], Smart(new SmartRule { Field = SmartField.Artist, Operator = SmartOperator.BeginsWith, Value = "BEYONCE" }));
        // % и _ в значении — обычные знаки, а не шаблон LIKE.
        Assert.Equal(["Deep_Track 100%"], Smart(new SmartRule { Field = SmartField.Title, Operator = SmartOperator.EndsWith, Value = "100%" }));
        Assert.Equal(["Deep_Track 100%"], Smart(new SmartRule { Field = SmartField.Title, Operator = SmartOperator.Contains, Value = "p_t" }));
        // «не равно» включает пустые значения.
        Assert.Contains("Без темпа", Smart(new SmartRule { Field = SmartField.Genre, Operator = SmartOperator.NotEqualTo, Value = "Рок" }));
    }

    [Fact]
    public void NumbersGroupsSortAndLimit()
    {
        Assert.Equal(["Ёлка", "Deep_Track 100%"], Smart(new SmartRule { Field = SmartField.Bpm, Operator = SmartOperator.Between, Value = "118", SecondValue = "125" }));
        Assert.Equal(["Без темпа"], Smart(new SmartRule { Field = SmartField.HasBpm, Operator = SmartOperator.EqualTo, Value = "false" }));
        var any = new SmartPlaylistDefinition
        {
            Root = new SmartRuleGroup
            {
                Operation = SmartGroupOperator.Any,
                Rules = [new SmartRule { Field = SmartField.Camelot, Operator = SmartOperator.EqualTo, Value = "8A" }],
                Groups = [new SmartRuleGroup { Rules = [new SmartRule { Field = SmartField.Year, Operator = SmartOperator.LessThan, Value = "1990" }] }],
            },
            SortField = SmartField.Bpm, Descending = true, Limit = 2,
        };
        Assert.Equal(["Группа крови", "Deep_Track 100%"], Smart(any));
        var none = new SmartPlaylistDefinition { Root = new SmartRuleGroup { Operation = SmartGroupOperator.None, Rules = [new SmartRule { Field = SmartField.Genre, Operator = SmartOperator.EqualTo, Value = "рок" }] } };
        Assert.DoesNotContain("Ёлка", Smart(none));
        Assert.Equal(["Deep_Track 100%"], Smart(new SmartRule { Field = SmartField.FileName, Operator = SmartOperator.EqualTo, Value = "3.MP3" }));
        Assert.Throws<SmartPlaylistSql.InvalidRuleException>(() => Smart(new SmartRule { Field = SmartField.Bpm, Operator = SmartOperator.GreaterThan, Value = "быстро" }));
    }

    [Fact]
    public void RatingRulesSeeUnratedTracks()
    {
        // Mac 1.1.8–1.1.9: «Рейтинг = 0», «< 3» и «Пусто» находят треки без оценки (NULL).
        _repo.SetRating([_tracks[0].Id], 5);
        _repo.SetRating([_tracks[1].Id], 2);
        var rule = (SmartOperator op, string v) => Smart(new SmartRule { Field = SmartField.Rating, Operator = op, Value = v });
        Assert.Equal(["Beyoncé Song", "Deep_Track 100%", "Без темпа"], rule(SmartOperator.EqualTo, "0"));
        Assert.Equal(["Группа крови", "Beyoncé Song", "Deep_Track 100%", "Без темпа"], rule(SmartOperator.LessThan, "3"));
        Assert.Equal(["Beyoncé Song", "Deep_Track 100%", "Без темпа"], rule(SmartOperator.IsEmpty, ""));
        Assert.Equal(["Ёлка", "Группа крови"], rule(SmartOperator.IsNotEmpty, ""));
        Assert.Equal(["Ёлка"], rule(SmartOperator.GreaterThan, "3"));
    }

    [Fact]
    public void JsonMatchesMacFormat()
    {
        // Формат Mac: ключи и значения перечислений — как в SmartPlaylist.swift.
        const string mac = """{"descending":true,"limit":50,"root":{"groups":[],"operation":"all","rules":[{"field":"bpm","operator":"between","secondValue":"130","value":"120"},{"field":"albumArtist","operator":"isNotEmpty","value":""}]},"sortField":"dateAdded"}""";
        var d = SmartPlaylistDefinition.FromJson(mac);
        Assert.Equal(SmartField.DateAdded, d.SortField);
        Assert.Equal(SmartOperator.Between, d.Root.Rules[0].Operator);
        Assert.Equal("130", d.Root.Rules[0].SecondValue);
        Assert.Equal(SmartField.AlbumArtist, d.Root.Rules[1].Field);
        var back = SmartPlaylistDefinition.FromJson(d.ToJson());
        Assert.Equal(d.ToJson(), back.ToJson());
        Assert.Contains("\"operator\":\"between\"", d.ToJson());
        Assert.DoesNotContain("secondValue\":null", d.ToJson());
    }

    [Fact]
    public void NestedPlaylistsShowChildEntriesAndDeleteLiftsChildren()
    {
        var parent = _repo.CreatePlaylist("Свадьба");
        var child = _repo.CreatePlaylist("Медленные", parent);
        _repo.AppendToPlaylist(parent, [_tracks[0].Id, _tracks[1].Id]);
        _repo.AppendToPlaylist(child, [_tracks[2].Id, _tracks[0].Id]); // повтор трека допустим
        var rows = _repo.Rows(new TrackSource.Playlist(parent), _tracks);
        Assert.Equal(["Ёлка", "Группа крови", "Beyoncé Song", "Ёлка"], rows.Select(r => r.Track.Title));
        Assert.All(rows, r => Assert.NotNull(r.EntryId));
        Assert.False(_repo.SetPlaylistParent(parent, child)); // внутрь собственного потомка нельзя
        _repo.DeletePlaylist(parent);
        var left = Assert.Single(_repo.Playlists());
        Assert.Equal("Медленные", left.Name);
        Assert.Null(left.ParentId);
        Assert.Equal(2, left.TrackCount);
    }

    [Fact]
    public void EntriesMoveAndRemoveWithoutGaps()
    {
        var p = _repo.CreatePlaylist("Сет");
        _repo.AppendToPlaylist(p, _tracks.Take(4).Select(t => t.Id).ToList());
        var rows = _repo.Rows(new TrackSource.Playlist(p), _tracks);
        _repo.MovePlaylistEntries(p, [rows[3].EntryId!.Value], 0);
        Assert.Equal(["Deep_Track 100%", "Ёлка", "Группа крови", "Beyoncé Song"], _repo.Rows(new TrackSource.Playlist(p), _tracks).Select(r => r.Track.Title));
        rows = _repo.Rows(new TrackSource.Playlist(p), _tracks);
        _repo.RemovePlaylistEntries([rows[1].EntryId!.Value]);
        rows = _repo.Rows(new TrackSource.Playlist(p), _tracks);
        Assert.Equal([0, 1, 2], rows.Select(r => r.Position!.Value));
        Assert.Equal(5, _repo.AllTracks().Count); // трек остался в медиатеке
        // Трек убрали из медиатеки — из плейлиста тоже, позиции без дыр.
        _repo.RemoveTracks([rows[0].Track.Id]);
        Assert.Equal([0, 1], _repo.Rows(new TrackSource.Playlist(p), _repo.AllTracks()).Select(r => r.Position!.Value));
    }

    [Fact]
    public void SmartPlaylistAsSourceAndCount()
    {
        var p = _repo.CreatePlaylist("8A", smart: new SmartPlaylistDefinition
        {
            Root = new SmartRuleGroup { Rules = [new SmartRule { Field = SmartField.Camelot, Operator = SmartOperator.EqualTo, Value = "8A" }] },
        });
        Assert.Equal(2, _repo.Playlists().Single().TrackCount);
        Assert.Equal(2, _repo.Rows(new TrackSource.Playlist(p), _tracks).Count);
        Assert.Equal("ёлка", TextFold.Fold("Ёлка").Replace('е', 'ё')); // свёртка: Ё → е
        Assert.Equal("beyonce", TextFold.Fold("Beyoncé"));
    }

    /// <summary>0.19.11: файл из Проводника встаёт перед записью, на которую его бросили.</summary>
    [Fact]
    public void InsertPutsTracksBeforeTheEntry()
    {
        var playlist = _repo.CreatePlaylist("Свадьба");
        _repo.AppendToPlaylist(playlist, _tracks.Take(3).Select(t => t.Id).ToList());
        var rows = _repo.PlaylistRows(playlist, _repo.AllTracks());
        var added = _repo.InsertIntoPlaylist(playlist, [_tracks[3].Id, _tracks[4].Id], rows[1].EntryId);
        Assert.Equal(2, added.Count);
        Assert.Equal([_tracks[0].Id, _tracks[3].Id, _tracks[4].Id, _tracks[1].Id, _tracks[2].Id], _repo.PlaylistOwnTrackIds(playlist));
        _repo.InsertIntoPlaylist(playlist, [_tracks[0].Id], beforeEntry: 999_999); // такой записи нет — в конец
        Assert.Equal(_tracks[0].Id, _repo.PlaylistOwnTrackIds(playlist)[^1]);
        Assert.Equal(Enumerable.Range(0, 6), _repo.PlaylistRows(playlist, _repo.AllTracks()).Select(r => r.Position ?? -1));
    }
}
