using Donskikh.Core;

namespace Donskikh.Core.Tests;

/// <summary>«Чёрный ящик» потока окна: на каком шаге окно зависло (отчёт c2255b, 0.19.6).</summary>
[Collection("ui-steps")]
public sealed class UiStepsTests
{
    [Fact]
    public void NestedStepsAreDescribedInOrderAndClosedAfterward()
    {
        var thread = new Thread(() =>
        {
            UiSteps.BindToCurrentThread();
            using (UiSteps.Enter("Играть/пауза"))
            {
                using (UiSteps.Enter("Звук: пауза"))
                {
                    var described = UiSteps.Describe();
                    Assert.Matches(@"^Играть/пауза \(\d+[.,]\d с\) → Звук: пауза \(\d+[.,]\d с\)$", described);
                }
                Assert.StartsWith("Играть/пауза", UiSteps.Describe());
                Assert.DoesNotContain("Звук", UiSteps.Describe());
            }
            Assert.Equal("", UiSteps.Describe());
        });
        thread.Start();
        thread.Join();
    }

    [Fact]
    public void StepsOfOtherThreadsAreNotRecorded()
    {
        UiSteps.BindToCurrentThread();
        string seen = "x";
        var other = new Thread(() => { using (UiSteps.Enter("фоновая работа")) seen = UiSteps.Describe(); });
        other.Start();
        other.Join();
        Assert.Equal("", seen);
    }

    [Fact]
    public void WatchdogSeesTheStepFromAnotherThreadWhileTheWindowIsStuck()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var ui = new Thread(() =>
        {
            UiSteps.BindToCurrentThread();
            using (UiSteps.Enter("Системная панель медиа"))
            {
                entered.Set();
                release.Wait(10_000);
            }
        });
        ui.Start();
        Assert.True(entered.Wait(5000));
        Assert.StartsWith("Системная панель медиа (", UiSteps.Describe());
        release.Set();
        ui.Join();
        Assert.Equal("", UiSteps.Describe());
    }
}
