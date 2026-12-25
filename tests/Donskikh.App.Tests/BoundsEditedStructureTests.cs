using Donskikh.Core.Mixing;
using Section = Donskikh.Core.Mixing.TrackSections.Section;
using Kind = Donskikh.Core.Mixing.TrackSections.Kind;

namespace Donskikh.App.Tests;

/// <summary>
/// Что сохраняют «Границы и метки» из частей (как Mac §98, аудит 08.12): видимые части вернули руками к найденным —
/// ручные части за краями звучания остаются; «Как нашёл анализ» — ручная разметка снимается целиком.
/// </summary>
public sealed class BoundsEditedStructureTests
{
    private static MixStructure S() =>
        new(120, 0, 0.9, 0, 16, 112, null, 6, Enumerable.Repeat((byte)8, 64).ToArray(), Enumerable.Repeat((byte)9, 64).ToArray());

    [Fact]
    public void PartsOutsidePlayedRangeSurviveUnlessReset()
    {
        // Ручная разметка всего трека; потом звучание укоротили до 20…100.
        Section[] full = [new(Kind.Intro, 0, 20), new(Kind.Main, 20, 40), new(Kind.Drop, 40, 56), new(Kind.Main, 56, 110), new(Kind.Outro, 110, 128)];
        var edited = S().WithSections(full, TrackSections.Sections(S(), 0, 128), 0, 128);
        var initial = TrackSections.Sections(edited, 20, 100)!;
        var analyzed = TrackSections.Sections(edited.ResettingEdits(), 20, 100)!;

        // Ничего не меняли — сохранять нечего.
        Assert.Null(BoundsCuesWindow.Edited(edited, initial, initial, analyzed, reset: false, 20, 100));
        // Видимые вернули руками к найденным — части за краями (вступление 0–20, концовка 110–128) остаются.
        var kept = BoundsCuesWindow.Edited(edited, analyzed, initial, analyzed, reset: false, 20, 100);
        Assert.NotNull(kept);
        Assert.Contains(kept!.Manual!, x => x.Kind == Kind.Outro && x.End == 128);
        Assert.Contains(kept.Manual!, x => x.Kind == Kind.Intro && x.Start == 0);
        // «Как нашёл анализ» — правки нет совсем.
        var reset = BoundsCuesWindow.Edited(edited, analyzed, initial, analyzed, reset: true, 20, 100);
        Assert.NotNull(reset);
        Assert.False(reset!.IsEdited);
        // Без прежней правки «Как нашёл анализ» ничего не меняет.
        Assert.Null(BoundsCuesWindow.Edited(S(), analyzed, analyzed, analyzed, reset: true, 20, 100));
    }
}
