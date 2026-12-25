namespace Donskikh.App;

/// <summary>
/// Закрытая проверка Windows-версии (решение автора 01.12.2026): пользоваться могут только подтверждённые доны
/// сообщества — код от бота «ключ», ключ привязан к компьютеру (как Mac 1.1.15). Установщик без ключа
/// бесполезен, поэтому пересылать его незачем. Проверки без человека (облако, тесты) окно не показывают.
/// Открыть для всех — поставить false.
/// </summary>
public static class TesterGate
{
    public const bool RequiresDonor = true;

    /// <summary>
    /// Сборка для тестеров (установщик, <c>-p:DonorGateStrict=true</c>): ключи проверок (<c>--fill-demo</c>,
    /// <c>--screenshot</c>, <c>--run-seconds</c>, <c>--ui-tour</c>) и DONSKIKH_DATA_DIR окно дона не обходят —
    /// иначе ярлык с таким ключом давал полный плеер без подтверждения (аудит 08.12). Облачные проверки и тесты
    /// собираются без этого.
    /// </summary>
#if DONOR_GATE_STRICT
    public const bool Strict = true;
#else
    public const bool Strict = false;
#endif
}
