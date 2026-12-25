using System.Text.Json;

namespace Donskikh.Core;

/// <summary>Выпуск Windows-версии на сервере — как <c>AppRelease</c> на Mac, только установщик <c>.exe</c>.</summary>
public sealed record AppRelease(string Version, string Title, string Notes, string PageUrl, string? SetupUrl, long? SetupSize,
    string? Signature = null);

/// <summary>
/// Подпись обновлений — как у Mac 1.1.13 (аудит 01.12, P1): установщик скачивается и запускается, только если файл
/// <c>…-setup.exe.sig</c> (Ed25519, ключ автора) сходится с открытым ключом в программе. Подписана строка с версией
/// и SHA-256 установщика — старый подписанный установщик не выдать за новую версию; в строке слово «windows» —
/// образ Mac с подписью не выдать за установщик Windows. Подписывает <c>tools/UpdateSign</c> (ключ — вне репозитория).
/// </summary>
public static class UpdateSignature
{
    /// <summary>Открытый ключ автора — тот же, что в Mac-версии (закрытый — «Инструменты/Подпись/update_ed25519.key»).</summary>
    public const string PublicKey = "AJgSw3lQjSSEgfPVBpkW6lGclzCl2IRDxW3O9tI/qzo=";
    public const int MaxSignatureBytes = 512;

    public static byte[] Message(string version, Stream setup)
    {
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(setup));
        return System.Text.Encoding.UTF8.GetBytes($"DONSKIKH-Media-Player-windows-update\nversion={version}\nsha256={digest}\n");
    }

    /// <summary><paramref name="signature"/> — содержимое файла .sig (base64, перевод строки допускается).</summary>
    public static bool IsValid(Stream setup, string version, byte[] signature, string publicKey = PublicKey)
    {
        try
        {
            if (signature.Length > MaxSignatureBytes) return false;
            var raw = Convert.FromBase64String(System.Text.Encoding.UTF8.GetString(signature).Trim());
            var key = Convert.FromBase64String(publicKey);
            if (raw.Length != Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.SignatureSize || key.Length != Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.PublicKeySize) return false;
            var message = Message(version, setup);
            return Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.Verify(raw, 0, key, 0, message, 0, message.Length);
        }
        catch (FormatException) { return false; }
    }

    public static byte[] Sign(byte[] privateKey, Stream setup, string version)
    {
        var message = Message(version, setup);
        var signature = new byte[Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.SignatureSize];
        Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.Sign(privateKey, 0, message, 0, message.Length, signature, 0);
        return signature;
    }

    public static string PublicKeyOf(byte[] privateKey)
    {
        var pub = new byte[Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.PublicKeySize];
        Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.GeneratePublicKey(privateKey, 0, pub, 0);
        return Convert.ToBase64String(pub);
    }
}

/// <summary>Номера версий сравниваются по числам: 1.0.100 новее 1.0.99 (перенос <c>AppVersion</c> с Mac).</summary>
public static class AppVersion
{
    public static int[] Components(string text)
    {
        var t = text.Trim();
        if (t.StartsWith('v') || t.StartsWith('V')) t = t[1..];
        return t.Split('.', '-').Select(part =>
        {
            var digits = new string(part.TakeWhile(char.IsAsciiDigit).ToArray());
            return int.TryParse(digits, out var n) ? n : 0;
        }).ToArray();
    }

    public static bool IsNewer(string candidate, string current)
    {
        var a = Components(candidate);
        var b = Components(current);
        if (a.Length == 0) return false;
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y) return x > y;
        }
        return false;
    }
}

/// <summary>Правила обновлений, общие с Mac: что предлагать и как разобрать ответ сервера.</summary>
public static class UpdateRules
{
    /// <summary>Интервал проверки, пока плеер открыт.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);

    public static bool ShouldOffer(AppRelease release, string current, string? skipped, bool userInitiated) =>
        AppVersion.IsNewer(release.Version, current) && (userInitiated || release.Version != skipped);

    public static bool IsReleaseVersion(string version) =>
        System.Text.RegularExpressions.Regex.IsMatch(version, @"\A(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}\z");

    public static AppRelease Parse(string json, Uri latestEndpoint)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var version = root.GetProperty("version").GetString() ?? "";
        var signature = root.GetProperty("signature").GetString() ?? "";
        var size = root.GetProperty("size").GetInt64();
        var notes = root.GetProperty("notes").GetString() ?? "";
        if (root.GetProperty("platform").GetString() != "windows-x64" || !IsReleaseVersion(version) ||
            size < 2 || signature.Length != 88 || Convert.FromBase64String(signature).Length != 64 || notes.Length > 16000)
            throw new FormatException("Некорректный выпуск Windows.");
        var setup = new Uri(latestEndpoint, "download/" + version);
        return new AppRelease(version, $"DONSKIKH Media Player {version}", notes, "", setup.AbsoluteUri, size, signature);
    }
}
