using Donskikh.Core;
using Donskikh.Core.Library;
using Donskikh.Core.Models;

namespace Donskikh.Core.Tests;

public class CamelotTests
{
    [Theory]
    [InlineData("Am", "8A")]
    [InlineData("C", "8B")]
    [InlineData("F# minor", "11A")]
    [InlineData("Dbm", "12A")]
    [InlineData("C#m", "12A")]
    [InlineData("Bb", "6B")]
    [InlineData("E major", "12B")]
    [InlineData("G♯m", "1A")]
    [InlineData("8a", "8A")]
    [InlineData("08A", "8A")]
    [InlineData(" 11b ", "11B")]
    public void ParsesKeys(string input, string expected) => Assert.Equal(expected, Camelot.FromKey(input));

    [Theory]
    [InlineData("")]
    [InlineData("H")]
    [InlineData("13A")]
    [InlineData("0B")]
    [InlineData("Am7")]
    [InlineData(null)]
    public void RejectsGarbage(string? input) => Assert.Null(Camelot.FromKey(input));

    [Fact]
    public void WheelColorsMatchMacFormula()
    {
        // 1A: оттенок 170°, 7A — красный (350°), 12B — 200°.
        Assert.Equal(170 / 360.0, Camelot.WheelColorFor("1A")!.Value.Hue, 6);
        Assert.Equal(350 / 360.0, Camelot.WheelColorFor("7A")!.Value.Hue, 6);
        Assert.Equal(200 / 360.0, Camelot.WheelColorFor("12B")!.Value.Hue, 6);
        Assert.Equal(0.72, Camelot.WheelColorFor("5A")!.Value.Saturation);
        Assert.Equal(0.97, Camelot.WheelColorFor("5B")!.Value.Brightness);
        Assert.Null(Camelot.WheelColorFor("Am"));
    }

    [Fact]
    public void HsbToRgb()
    {
        Assert.Equal(((byte)255, (byte)0, (byte)0), new Camelot.WheelColor(0, 1, 1).ToRgb());
        Assert.Equal(((byte)0, (byte)255, (byte)0), new Camelot.WheelColor(1 / 3.0, 1, 1).ToRgb());
        Assert.Equal(((byte)128, (byte)128, (byte)128), new Camelot.WheelColor(0.5, 0, 128 / 255.0).ToRgb());
    }

    // Те же наборы и ожидания, что в ManualMixAndKeyColorTests.swift macOS-версии.
    private static Track Row(long id, string? key, double? bpm) =>
        new() { Id = id, FilePath = $"T{id}", Title = $"T{id}", Format = "MP3", CamelotKey = key, Bpm = bpm };

    private static Track[] Rows =>
    [
        Row(1, "10A", 124), Row(2, "2A", 128), Row(3, null, 100),
        Row(4, "2A", 122), Row(5, "2B", 90), Row(6, "1A", null),
    ];

    private static long[] Ids(IEnumerable<Track> tracks) => tracks.Select(t => t.Id).ToArray();

    [Fact]
    public void KeyThenTempo() => Assert.Equal([6, 4, 2, 5, 1, 3], Ids(TrackSorting.KeyThenTempo(Rows)));

    [Fact]
    public void TempoThenKey() => Assert.Equal([5, 3, 4, 1, 2, 6], Ids(TrackSorting.TempoThenKey(Rows)));

    [Fact]
    public void EqualTempoFallsBackToKey() => Assert.Equal([3, 2, 1],
        Ids(TrackSorting.TempoThenKey([Row(1, "9A", 126), Row(2, "3B", 126), Row(3, "3A", 126)])));

    [Fact]
    public void DescendingVariantsMoveTogetherAndKeepUnknownLast()
    {
        Assert.Equal([1, 5, 2, 4, 6, 3], Ids(TrackSorting.KeyThenTempo(Rows, descending: true)));
        Assert.Equal([2, 1, 4, 3, 5, 6], Ids(TrackSorting.TempoThenKey(Rows, descending: true)));
        Assert.Equal([2, 3, 1], Ids(TrackSorting.TempoThenKey(
            [Row(1, "3A", 126), Row(2, "9A", 126), Row(3, "3B", 126)], descending: true)));
    }
}
