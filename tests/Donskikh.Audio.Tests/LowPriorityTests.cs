using Donskikh.Audio;

namespace Donskikh.Audio.Tests;

/// <summary>0.19.11: пониженный приоритет — только у чужого кода, иначе сборка мусора останавливает звук на секунды.</summary>
public class LowPriorityTests
{
    private static void OnThread(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { body(); } catch (Exception ex) { failure = ex; } });
        thread.Start();
        thread.Join();
        if (failure != null) throw new Exception(failure.Message, failure);
    }

    [Fact]
    public void PriorityIsLoweredOnlyInsideTheCall() => OnThread(() =>
    {
        Assert.Equal(ThreadPriority.Lowest, LowPriority.Native(() => Thread.CurrentThread.Priority));
        Assert.Equal(ThreadPriority.Normal, Thread.CurrentThread.Priority);
    });

    [Fact]
    public void PriorityReturnsAfterFailure() => OnThread(() =>
    {
        Assert.Throws<InvalidOperationException>(() => LowPriority.Native<int>(() => throw new InvalidOperationException()));
        Assert.Equal(ThreadPriority.Normal, Thread.CurrentThread.Priority);
    });
}
