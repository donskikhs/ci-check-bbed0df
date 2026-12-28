namespace Donskikh.Core.Mixing;

/// <summary>Чем гасится трек по кнопке «Фейд».</summary>
public enum FadeKind
{
    /// <summary>Громкость плавно уходит.</summary>
    Volume,
    /// <summary>Снизу вверх поднимается фильтр: сначала уходит бас, громкость — во второй половине.</summary>
    Filter,
    /// <summary>Трек уходит в затухающее эхо.</summary>
    Echo,
}

/// <summary>Уровни звука во время фейда — те же кривые, что у уходящего трека при сведении.</summary>
public static class FadeCurves
{
    public static readonly FadeKind[] All = Enum.GetValues<FadeKind>();
    public static readonly int[] SecondsOptions = [2, 4, 6, 10, 15];
    public const int DefaultSeconds = 4;

    public static string Title(this FadeKind kind) => kind switch
    {
        FadeKind.Filter => Localizer.T("Фильтром"),
        FadeKind.Echo => Localizer.T("Эхом"),
        _ => Localizer.T("Громкостью"),
    };

    public static DeckLevels At(FadeKind kind, double progress)
    {
        var p = Math.Clamp(progress, 0, 1);
        if (p >= 1) return DeckLevels.Neutral with { Volume = 0 };
        return kind switch
        {
            FadeKind.Filter => TransitionCurves.Levels(AutomixMode.Filter, p).Outgoing,
            FadeKind.Echo => TransitionCurves.Levels(AutomixMode.EchoOut, p).Outgoing,
            _ => TransitionCurves.Levels(AutomixMode.Crossfade, p).Outgoing,
        };
    }
}
