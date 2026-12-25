namespace Donskikh.Core.Tests;

/// <summary>
/// Настоящий ключ бота (если задан DONSKIKH_REAL_DONOR_TOKEN — только при ручной проверке на машине автора; в репозиторий
/// ключ не попадает): Windows-версия проверяет подпись так же, как Mac (CryptoKit) — открытым ключом бота.
/// </summary>
public sealed class DonorRealKeyTests
{
    [Fact]
    public void RealBotKeyVerifiesWithBotPublicKey()
    {
        if (Environment.GetEnvironmentVariable("DONSKIKH_REAL_DONOR_TOKEN") is not { Length: > 0 } token) return;
        var payload = DonorLicense.Verify(token);
        Assert.NotNull(payload);
        Assert.Equal(16, payload!.Subject.Length);
    }
}
