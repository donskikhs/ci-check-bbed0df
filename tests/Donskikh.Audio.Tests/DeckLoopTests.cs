namespace Donskikh.Audio.Tests;

/// <summary>Петли и мгновенные переходы деки: каждый кадр источника хранит свой номер — видно, какой кадр прозвучал.</summary>
public class DeckLoopTests
{
    private const int Rate = 48000;

    /// <summary>Кадр n: левый = (n % 4096) / 4096, правый = (n / 4096) / 4096 — номер читается без потерь.</summary>
    internal sealed class CounterSource(double seconds) : IFrameSource
    {
        private long _pos;
        public int Channels => 2;
        public int SampleRate => Rate;
        public long LengthFrames { get; } = (long)(seconds * Rate);
        public int Read(Span<float> d)
        {
            var n = (int)Math.Min(d.Length / 2, LengthFrames - _pos);
            for (var i = 0; i < n; i++)
            {
                var f = _pos + i;
                d[i * 2] = f % 4096 / 4096f;
                d[i * 2 + 1] = f / 4096 / 4096f;
            }
            _pos += Math.Max(0, n);
            return Math.Max(0, n);
        }
        public void Seek(long frame) => _pos = Math.Clamp(frame, 0, LengthFrames);
        public void Dispose() { }
    }

    private static long Frame(float l, float r) => (long)Math.Round(r * 4096) * 4096 + (long)Math.Round(l * 4096);

    private static Deck Playing(double seconds = 60)
    {
        var deck = new Deck(prefetch: false);
        deck.Load(new CounterSource(seconds));
        deck.Volume = 1;
        deck.Cue(TimeSpan.Zero);
        deck.PlayNow();
        return deck;
    }

    private static long[] Render(Deck deck, double seconds, int block = 480)
    {
        var frames = (int)(seconds * Rate);
        var result = new long[frames];
        var buffer = new float[block * 2];
        for (var done = 0; done < frames; done += block)
        {
            var n = Math.Min(block, frames - done);
            deck.Render(buffer.AsSpan(0, n * 2), 2, Rate);
            for (var i = 0; i < n; i++) result[done + i] = Frame(buffer[i * 2], buffer[i * 2 + 1]);
        }
        return result;
    }

    /// <summary>Каждый следующий кадр — следующий по файлу, кроме мест, где разрешён скачок.</summary>
    private static List<(long From, long To)> Jumps(long[] frames)
    {
        var jumps = new List<(long, long)>();
        for (var i = 1; i < frames.Length; i++) if (frames[i] != frames[i - 1] + 1) jumps.Add((frames[i - 1], frames[i]));
        return jumps;
    }

    private static float[] CounterAudio(long from, int frames)
    {
        var a = new float[frames * 2];
        for (var i = 0; i < frames; i++) { var f = from + i; a[i * 2] = f % 4096 / 4096f; a[i * 2 + 1] = f / 4096 / 4096f; }
        return a;
    }

    /// <summary>
    /// Плавный Beat Jump (Mac 1.1.13): в точке подмены звук продолжается ровно с места назначения, 12 мс сводятся,
    /// после подготовленного звука — дальше по файлу без шва.
    /// </summary>
    [Fact]
    public void BeatJumpSpliceIsExactAndSeamless()
    {
        var deck = Playing();
        Render(deck, 1.0);
        Assert.True(deck.ScheduleSplice(2.0, 1.0, CounterAudio(48000, (int)(0.6 * Rate)), 0.5));
        Assert.True(deck.HasPendingSplice);
        var frames = Render(deck, 2.5);
        Assert.False(deck.HasPendingSplice);
        var fade = (int)Math.Round(Deck.SpliceFadeSeconds * Rate);
        var at = Array.IndexOf(frames, 95999L);
        Assert.True(at > 0, "до подмены — подряд по файлу");
        Assert.Empty(Jumps(frames[..(at + 1)]));
        // После склейки — точно место назначения и дальше подряд (в том числе через конец подготовленного звука).
        var after = frames[(at + 1 + fade)..];
        Assert.Equal(48000 + fade, after[0]);
        Assert.Empty(Jumps(after));
        Assert.True(after.Length > 0.6 * Rate, "дальше подготовленного звука — из файла");
    }

    /// <summary>Чтение уже прошло точку подмены — оба места сдвигаются на целое число долей: ритм сохраняется.</summary>
    [Fact]
    public void LateSpliceShiftsByWholeBeats()
    {
        var deck = Playing();
        Render(deck, 1.0);
        Assert.True(deck.ScheduleSplice(0.9, 0.4, CounterAudio((long)(0.4 * Rate), (int)(0.6 * Rate)), 0.25));
        var frames = Render(deck, 1.0);
        var jump = Jumps(frames).First();
        Assert.Equal(55199L, jump.From); // подмена на 1,15 с (0,9 + доля 0,25)
        var fade = (int)Math.Round(Deck.SpliceFadeSeconds * Rate);
        var at = Array.IndexOf(frames, jump.From);
        Assert.Equal(31200L + fade, frames[at + 1 + fade]);
        Assert.False(deck.ScheduleSplice(5, 4.99, CounterAudio(0, 100), 0.5), "материала меньше склейки — нельзя");
    }

    /// <summary>Аудит 01.12: перемотка и петля отменяют запланированный прыжок; чужой трек и место за концом — нельзя.</summary>
    [Fact]
    public void SpliceIsCancelledAndGuarded()
    {
        var deck = Playing(10);
        Render(deck, 1.0);
        var slot = deck.CurrentSlot;
        Assert.NotNull(slot);
        Assert.False(deck.ScheduleSplice(2.0, 1.0, CounterAudio(48000, (int)(0.6 * Rate)), 0.5, new object()), "звук для другого трека");
        Assert.False(deck.ScheduleSplice(9.999, 1.0, CounterAudio(48000, (int)(0.6 * Rate)), 0.5, slot), "подмена за концом файла");
        Assert.True(deck.ScheduleSplice(2.0, 1.0, CounterAudio(48000, (int)(0.6 * Rate)), 0.5, slot));
        Assert.Equal((2.0, 1.0), deck.PendingSplice!.Value);
        deck.Seek(TimeSpan.FromSeconds(5));
        Assert.False(deck.HasPendingSplice, "перемотка отменяет прыжок");
        Render(deck, 0.5);
        Assert.True(deck.ScheduleSplice(6.0, 3.0, CounterAudio(3 * 48000, (int)(0.6 * Rate)), 0.5, slot));
        Assert.True(deck.TrySetLoop(5.2, 5.4));
        Assert.False(deck.HasPendingSplice, "петля отменяет прыжок");
        // Звук петли читали для другого трека (пока читали, трек сменился) — петля не ставится (Mac 1.1.14).
        Assert.False(deck.SetLoop(6.0, 6.5, CounterAudio(6 * 48000, (int)(0.5 * Rate)), new object()));
    }

    /// <summary>Слышимое место (Mac 1.1.14): отстаёт от отданного звука на блок и задержку вывода, затем догоняет по часам.</summary>
    [Fact]
    public async Task LivePositionFollowsClockAndLatency()
    {
        Deck.OutputLatencySeconds = 0.03;
        var deck = Playing();
        Render(deck, 1.0, block: 480);
        var rendered = deck.Position.TotalSeconds;
        var live = deck.LivePosition.TotalSeconds;
        Assert.InRange(rendered - live, 0.02, 0.045); // 10 мс блока + 30 мс задержки (минус прошедшее)
        await Task.Delay(80);
        Assert.Equal(rendered, deck.LivePosition.TotalSeconds, 3); // догнал, но не дальше отданного
        deck.Pause();
        Render(deck, 0.1);
        Assert.Equal(deck.Position, deck.LivePosition);
    }

    [Fact]
    public void LoopBehindFromMemoryKeepsPhaseAndExitsSeamlessly()
    {
        var deck = Playing();
        var before = Render(deck, 2.0);
        Assert.Empty(Jumps(before));
        Assert.True(deck.TrySetLoop(1.0, 1.5), "звук петли — из памяти");
        Assert.Equal((1.0, 1.5), deck.LoopRange!.Value);
        var looped = Render(deck, 3.0);
        // Звук только из петли, по кругу; скачки — только конец → начало.
        Assert.All(looped.Skip(500), f => Assert.InRange(f, 48000, 71999));
        Assert.All(Jumps(looped).Skip(1), j => Assert.Equal((71999L, 48000L), j));
        Assert.True(Jumps(looped).Count >= 5);
        // Позиция для показа — внутри петли.
        Assert.InRange(deck.Position.TotalSeconds, 1.0, 1.5);
        deck.ReleaseLoop();
        Assert.Null(deck.LoopRange);
        var after = Render(deck, 1.0);
        // Доигрывает круг до конца петли и идёт дальше по файлу без шва.
        var jumps = Jumps(after);
        Assert.True(jumps.Count <= 1);
        Assert.Contains(72000L, after);
        Assert.Equal(after[^1], after[Array.IndexOf(after, 72000L)] + (after.Length - 1 - Array.IndexOf(after, 72000L)));
    }

    [Fact]
    public void LoopAroundCurrentPlaceRecordsFirstPass()
    {
        var deck = Playing();
        Render(deck, 1.0);
        Assert.True(deck.TrySetLoop(0.9, 1.3));
        var looped = Render(deck, 2.0);
        var jumps = Jumps(looped);
        Assert.NotEmpty(jumps);
        Assert.All(jumps, j => Assert.Equal((62399L, 43200L), j));
        Assert.True(looped[0] >= 48000 && looped[0] < 48000 + 600, "сразу без прыжка");
    }

    [Fact]
    public void ResizeShorterAndLongerWhileLooping()
    {
        var deck = Playing();
        Render(deck, 2.0);
        Assert.True(deck.TrySetLoop(1.0, 2.0));
        Render(deck, 0.7);
        // Короче (то же начало): та же доля круга, дальше — круг 1,0…1,5.
        Assert.True(deck.TrySetLoop(1.0, 1.5));
        var shorter = Render(deck, 2.0);
        Assert.All(shorter.Skip(600), f => Assert.InRange(f, 48000, 71999));
        // Длиннее: до прежнего конца — из памяти, дальше — из файла, круг 1,0…2,5.
        Assert.True(deck.TrySetLoop(1.0, 2.5));
        var longer = Render(deck, 4.0);
        Assert.Contains(119999L, longer);
        Assert.All(Jumps(longer), j => Assert.Equal((119999L, 48000L), j));
    }

    [Fact]
    public void JumpToRecentPlaceAndToProvidedSound()
    {
        var deck = Playing();
        Render(deck, 3.0);
        Assert.True(deck.JumpTo(1.0), "назад в пределах 30 с — из памяти");
        var back = Render(deck, 0.5);
        var j = Jumps(back);
        Assert.Single(j);
        Assert.Equal(48000L, j[0].To);
        Assert.True(back.ToList().IndexOf(48000) < 600, "переход сразу (не позже ~12 мс)");
        // Вперёд, далеко: звук подаёт вызывающий (2 с с 20-й секунды), дальше — файл с 22 с без шва.
        Assert.False(deck.JumpTo(20.0));
        var snippet = new float[2 * Rate * 2];
        var source = new CounterSource(60);
        source.Seek(20 * Rate);
        source.Read(snippet);
        Assert.True(deck.JumpTo(20.0, snippet));
        var ahead = Render(deck, 3.0);
        var jumps = Jumps(ahead);
        Assert.Single(jumps);
        Assert.Equal(20L * Rate, jumps[0].To);
        Assert.Contains(22L * Rate, ahead);
        Assert.InRange(deck.Position.TotalSeconds, 22.4, 23.0);
    }

    [Fact]
    public void SavedLoopAheadNeedsSoundAndSeekCancelsLoop()
    {
        var deck = Playing();
        Render(deck, 1.0);
        Assert.False(deck.TrySetLoop(10, 11), "звука впереди нет в памяти");
        var buffer = new float[Rate * 2];
        var source = new CounterSource(60);
        source.Seek(10 * Rate);
        source.Read(buffer);
        Assert.True(deck.SetLoop(10, 11, buffer));
        var looped = Render(deck, 2.5);
        Assert.All(looped.Skip(600), f => Assert.InRange(f, 480000, 527999));
        deck.ReleaseLoop();
        var after = Render(deck, 1.5);
        Assert.Contains(528000L, after);
        // Перемотка снимает петлю.
        Assert.True(deck.TrySetLoop(11, 11.5));
        deck.Seek(TimeSpan.FromSeconds(30));
        Assert.Null(deck.LoopRange);
    }
}
