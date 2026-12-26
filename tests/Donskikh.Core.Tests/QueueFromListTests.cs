using Donskikh.Core.Models;
using Donskikh.Core.Player;

namespace Donskikh.Core.Tests;

/// <summary>Отчёт dd38bc: трек стоит в списке дважды, щелчок по второму запускал первый.</summary>
public class QueueFromListTests
{
    [Theory]
    [InlineData("1 2 1 3", 2, "2 1 3", 1)] // щелчок по второму «1»: дальше «3», а не «2»
    [InlineData("1 2 1 3", 0, "1 2 3", 0)]
    [InlineData("1 2 1 3", 1, "2 1 3", 0)] // «1» снова встретится ниже — там он и сыграет
    [InlineData("5 6 7", 1, "5 6 7", 1)]
    [InlineData("4 4 4", 2, "4", 0)]
    public void StartsFromClickedRow(string list, int at, string expected, int index)
    {
        var tracks = list.Split(' ').Select(id => new Track { Id = long.Parse(id), Title = id, Format = "MP3", FilePath = $"/{id}.mp3" }).ToList();
        var (queue, start) = QueueFromList.Build(tracks, at);
        Assert.Equal(expected, string.Join(' ', queue.Select(t => t.Id)));
        Assert.Equal(index, start);
        Assert.Same(tracks[at], queue[start]);
    }

    /// <summary>Отчёт 1d7b35: очередь повторяет изменившийся плейлист, играющий трек остаётся на своём месте.</summary>
    [Theory]
    [InlineData("1 2 9 3", "1 2 3", 1, "1 2 9 3", 1)]     // добавили под играющим
    [InlineData("3 1 2", "1 2 3", 1, "3 1 2", 2)]         // переставили
    [InlineData("1 3 4", "1 2 3 4", 1, "1 2 3 4", 1)]     // играющий убрали: доигрывает, дальше тот, что был под ним
    [InlineData("3 4", "1 2 3 4", 1, "2 3 4", 0)]         // убрали и сыгранные
    [InlineData("1 2 3 1 4", "1 2 3 4", 2, "2 3 1 4", 1)] // сыгранный поставили ниже ещё раз
    [InlineData("5 2 1 2 3", "1 2 3", 1, "5 1 2 3", 2)]   // играющий теперь дважды: играет та строка, у которой прежние соседи
    [InlineData("7 8", "1", 0, "1 7 8", 0)]
    public void FollowsChangedPlaylist(string list, string queue, int current, string expected, int index)
    {
        List<Track> Make(string ids) => ids.Split(' ').Select(id => new Track { Id = long.Parse(id), Title = id, Format = "MP3", FilePath = $"/{id}.mp3" }).ToList();
        var next = QueueFromList.Follow(Make(list), Make(queue), current)!.Value;
        Assert.Equal(expected, string.Join(' ', next.Tracks.Select(t => t.Id)));
        Assert.Equal(index, next.Index);
        Assert.Null(QueueFromList.Follow([], Make(queue), current));
    }
}
