namespace Donskikh.Audio.Tests;

/// <summary>Задержка вывода — общая на весь плеер, её выставляет открытая карта: рядом с тестами карты не запускать.</summary>
[Collection("audio-device")]
public class LivePositionTests
{
    /// <summary>Слышимое место (Mac 1.1.14): отстаёт от отданного звука на блок и задержку вывода, затем догоняет по часам.</summary>
    [Fact]
    public async Task LivePositionFollowsClockAndLatency()
    {
        var latency = Deck.OutputLatencySeconds;
        Deck.OutputLatencySeconds = 0.03;
        var deck = DeckLoopTests.Playing();
        DeckLoopTests.Render(deck, 1.0, block: 480);
        var rendered = deck.Position.TotalSeconds;
        var live = deck.LivePosition.TotalSeconds;
        Assert.InRange(rendered - live, 0.02, 0.045); // 10 мс блока + 30 мс задержки (минус прошедшее)
        await Task.Delay(80);
        Assert.Equal(rendered, deck.LivePosition.TotalSeconds, 3); // догнал, но не дальше отданного
        deck.Pause();
        DeckLoopTests.Render(deck, 0.1);
        Assert.Equal(deck.Position, deck.LivePosition);
        Deck.OutputLatencySeconds = latency;
    }
}
