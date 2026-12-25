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
}
