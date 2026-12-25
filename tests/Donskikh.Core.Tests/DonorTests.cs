using System.Net;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace Donskikh.Core.Tests;

/// <summary>Подтверждение дона — перенос Donor110Tests (Mac 1.1.10): ключ бота (Ed25519), ссылка, файл, код из 6 знаков.</summary>
public sealed class DonorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("donskikh-donor-").FullName;
    private readonly byte[] _secret = new byte[Ed25519.SecretKeySize];
    private readonly string _publicKey;

    public DonorTests()
    {
        new Random(42).NextBytes(_secret);
        var pk = new byte[Ed25519.PublicKeySize];
        Ed25519.GeneratePublicKey(_secret, 0, pk, 0);
        _publicKey = Convert.ToBase64String(pk);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private static string B64u(byte[] data) => Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>Номер «этого» компьютера в тестах и номер другого.</summary>
    private const string Here = "0123456789abcdef0123456789abcdef";
    private const string Elsewhere = "fedcba9876543210fedcba9876543210";
    private const string Unbound = "";

    /// <summary>Ключ в формате бота (Донат-бот/bot/donorkey.py); mid пустой — ключ без привязки (прежние версии).</summary>
    private string Token(string kind = "don", string sub = "0123456789abcdef", long iat = 1_800_000_000, byte[]? secret = null, string mid = Here)
    {
        var midField = mid == "" ? "" : ",\"mid\":\"" + mid + "\"";
        var head = "DMP1." + B64u(Encoding.UTF8.GetBytes($$"""{"iat":{{iat}},"kind":"{{kind}}"{{midField}},"sub":"{{sub}}"}"""));
        var message = Encoding.UTF8.GetBytes(head);
        var signature = new byte[Ed25519.SignatureSize];
        Ed25519.Sign(secret ?? _secret, 0, message, 0, message.Length, signature, 0);
        return head + "." + B64u(signature);
    }

    private DonorLicense License(string name = "donor.json", string machine = Here) => new(Path.Combine(_dir, name), _publicKey, machine);

    [Fact]
    public void BotPublicKeyIsValid() => Assert.Equal(32, Convert.FromBase64String(DonorLicense.BotPublicKey).Length);

    [Fact]
    public void VerifyAcceptsOnlySignedDonKeys()
    {
        var good = Token();
        var payload = DonorLicense.Verify(good, _publicKey)!;
        Assert.Equal("0123456789abcdef", payload.Subject);
        Assert.Equal(1_800_000_000, payload.IssuedAt.ToUnixTimeSeconds());
        Assert.NotNull(DonorLicense.Verify($"  {good}\n", _publicKey));
        var parts = good.Split('.');
        parts[1] = B64u(Encoding.UTF8.GetBytes("""{"iat":1,"kind":"don","sub":"ffffffffffffffff"}"""));
        Assert.Null(DonorLicense.Verify(string.Join('.', parts), _publicKey)); // подделка содержимого
        Assert.Null(DonorLicense.Verify(Token(kind: "guest"), _publicKey)); // не дон
        var other = new byte[32];
        new Random(7).NextBytes(other);
        Assert.Null(DonorLicense.Verify(Token(secret: other), _publicKey)); // чужая подпись
        foreach (var junk in new[] { "", "DMP1", "DMP1.a.b", "DMP2." + good[5..], "x.y.z" })
            Assert.Null(DonorLicense.Verify(junk, _publicKey));
    }

    [Fact]
    public void AcceptPersistsAndSurvivesRestart()
    {
        var donor = License();
        Assert.False(donor.IsConfirmed);
        Assert.False(donor.Accept("мусор"));
        Assert.True(donor.Accept(Token()));
        Assert.True(License().IsConfirmed); // подтверждение сохраняется
        Assert.False(donor.Accept("мусор"));
        Assert.True(donor.IsConfirmed); // плохой ключ не снимает прежнее подтверждение
    }

    [Fact]
    public void ConfirmLinkAndKeyFile()
    {
        var donor = License();
        Assert.Null(donor.AcceptUrl("https://example.com/?t=x"));
        Assert.False(donor.AcceptUrl("donskikh://confirm?t=bad"));
        // Ссылки и файлы прежних версий — ключ без привязки: не принимаются (0.17.0, как Mac 1.1.15).
        Assert.False(donor.AcceptUrl($"donskikh://confirm?t={Token(mid: Unbound)}"));
        var file = Path.Combine(_dir, "Ключ дона.donskikhkey");
        File.WriteAllText(file, Token(mid: Unbound) + "\n");
        Assert.False(donor.AcceptKeyFile(file));
        Assert.False(donor.IsConfirmed);
        // Ключ, привязанный к этому компьютеру, годится, откуда бы ни пришёл.
        Assert.True(donor.AcceptUrl($"donskikh://confirm?t={Token()}"));
        Assert.True(donor.IsConfirmed);
    }

    [Fact]
    public void KeyWorksOnlyOnItsComputer()
    {
        var donor = License();
        Assert.False(donor.Accept(Token(mid: Elsewhere))); // ключ другого компьютера
        Assert.False(donor.Accept(Token(mid: Unbound))); // ключ прежних версий, без номера
        Assert.False(donor.Accept(Token(mid: "ABC"))); // испорченный номер
        Assert.False(donor.IsConfirmed);
        Assert.True(donor.Accept(Token()));
        Assert.Equal(Here, donor.Info!.Machine);
        // Подтверждение (donor.json), скопированное на другой компьютер, там не действует.
        Assert.True(License().IsConfirmed);
        Assert.False(License(machine: Elsewhere).IsConfirmed);
        // Чужую подпись номер не спасает; разбор без номера видит, к чему привязан ключ.
        Assert.Null(DonorLicense.Verify(Token(), _publicKey, Elsewhere));
        Assert.Equal(Here, DonorLicense.Verify(Token(), _publicKey)!.Machine);
        Assert.Null(DonorLicense.Verify(Token(mid: Unbound), _publicKey)!.Machine);
    }

    [Fact]
    public void ConfirmationFromOlderVersionNeedsNewCode()
    {
        // 0.16.x сохраняла ключ без номера — после обновления дон вводит новый код один раз.
        File.WriteAllText(Path.Combine(_dir, "donor.json"), $$"""{"token":"{{Token(mid: Unbound)}}","welcomeShown":true}""");
        var donor = License();
        Assert.False(donor.IsConfirmed);
        Assert.False(donor.RegisterWelcome()); // приветствие уже было
        Assert.True(donor.Accept(Token()));
        Assert.True(License().IsConfirmed);
    }

    [Fact]
    public void MachineIdIsStableAndAnonymous()
    {
        var id = MachineId.Make("6f1c2a5e-0b8d-4c1e-9a3f-2d7e8b9c0a1b")!;
        Assert.True(MachineId.IsValid(id));
        Assert.Equal(id, MachineId.Make("  6F1C2A5E-0B8D-4C1E-9A3F-2D7E8B9C0A1B\n")); // регистр и пробелы не важны
        Assert.NotEqual(id, MachineId.Make("6f1c2a5e-0b8d-4c1e-9a3f-2d7e8b9c0a1c"));
        Assert.DoesNotContain("6f1c2a5e", id); // сам идентификатор в номер не попадает
        Assert.Null(MachineId.Make(null));
        Assert.Null(MachineId.Make("  "));
        Assert.False(MachineId.IsValid("ABCDEF0123456789ABCDEF0123456789"));
        // Номер этого компьютера (Windows — из реестра, иначе — сохранённый случайный) не меняется между запусками.
        var here = MachineId.ForThisComputer(_dir);
        Assert.True(MachineId.IsValid(here));
        Assert.Equal(here, MachineId.ForThisComputer(_dir));
        Assert.Equal(here, new DonorLicense(Path.Combine(_dir, "donor.json"), _publicKey).Machine);
    }

    private sealed class FakeBot(string good) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public List<string> Queries { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var code = request.RequestUri!.Segments[^1];
            Asked.Add(code);
            Queries.Add(request.RequestUri.Query);
            return code switch
            {
                "K7Q2MZ" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(good) }),
                "AAAAAA" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("не ключ") }),
                "BBBBBB" => throw new HttpRequestException("нет сети"),
                _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("not found") }),
            };
        }
    }

    [Fact]
    public async Task ConfirmByCode()
    {
        var donor = License();
        var bot = new FakeBot(Token());
        var http = new HttpClient(bot);
        Assert.Equal(DonorLicense.ConfirmResult.BadCode, await donor.ConfirmCodeAsync("12", http));
        Assert.Equal(DonorLicense.ConfirmResult.NotFound, await donor.ConfirmCodeAsync("ZZZZZZ", http));
        Assert.Equal(DonorLicense.ConfirmResult.Network, await donor.ConfirmCodeAsync("BBBBBB", http));
        Assert.Equal(DonorLicense.ConfirmResult.BadKey, await donor.ConfirmCodeAsync("AAAAAA", http));
        Assert.False(donor.IsConfirmed);
        Assert.Equal(DonorLicense.ConfirmResult.Confirmed, await donor.ConfirmCodeAsync("k7q2-mz", http)); // любой регистр, дефис
        Assert.True(donor.IsConfirmed);
        Assert.DoesNotContain("12", bot.Asked); // неверный код в сеть не уходит
        Assert.All(bot.Queries, q => Assert.Equal("?m=" + Here, q)); // бот получает номер компьютера и больше ничего
        // Бот прислал ключ для другого компьютера (или без номера — старый бот) — не подходит.
        var stale = License("stale.json");
        Assert.Equal(DonorLicense.ConfirmResult.BadKey, await stale.ConfirmCodeAsync("K7Q2MZ", new HttpClient(new FakeBot(Token(mid: Unbound)))));
        Assert.Equal(DonorLicense.ConfirmResult.BadKey, await stale.ConfirmCodeAsync("K7Q2MZ", new HttpClient(new FakeBot(Token(mid: Elsewhere)))));
        Assert.False(stale.IsConfirmed);
        Assert.Equal("donat-bot.containerapps.ru", new Uri(DonorLicense.VerifyBase).Host);
    }

    [Fact]
    public void WelcomeShownOnceAndNotToDons()
    {
        var donor = License();
        Assert.True(donor.RegisterWelcome());
        Assert.False(donor.RegisterWelcome());
        var don = License("don.json");
        Assert.True(don.Accept(Token()));
        Assert.False(don.RegisterWelcome()); // донам окно не показывается
    }

    [Fact]
    public void KeyRequestTextAndContactRequired()
    {
        Assert.False(DonorLicense.IsUsableContact("  "));
        Assert.False(DonorLicense.IsUsableContact("ab"));
        Assert.True(DonorLicense.IsUsableContact(" @ivan "));
        var text = ReportSender.KeyRequestText("0.14.0", "Windows 11 · X64", "  @ivan\nв Telegram ", " хочу плеер ");
        Assert.Equal("🔑 Заявка на ключ дона · DONSKIKH Media Player 0.14.0 (Windows)\nWindows 11 · X64\nКонтакт: @ivan в Telegram\n\nхочу плеер\n\n"
                     + "Выдать (написать боту в ВК): выдай ключ @ivan в Telegram", text);
        Assert.EndsWith("Контакт: ivan@mail.ru\n\nВыдать (написать боту в ВК): выдай ключ ivan@mail.ru",
            ReportSender.KeyRequestText("1", "W", "ivan@mail.ru", ""));
        Assert.True(ReportSender.KeyRequestText("1", "W", "x", new string('ж', 9000)).Length <= ReportSender.MessageLimit);
    }
}
