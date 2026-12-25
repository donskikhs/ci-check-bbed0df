namespace Donskikh.App.Tests;

/// <summary>Список идёт к играющей копии трека, а не к первой (Mac 1.1.18).</summary>
public sealed class PlayingRowTests
{
    [Theory]
    [InlineData(90, 100)]
    [InlineData(0, 3)]
    [InlineData(52, 50)]
    [InlineData(75, 100)]
    public void NearestCopyIsChosen(int near, int expected) => Assert.Equal(expected, MainWindow.Nearest([3, 50, 100], near));
}
