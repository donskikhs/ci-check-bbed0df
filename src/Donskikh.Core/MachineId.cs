using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Donskikh.Core;

/// <summary>
/// Обезличенный номер этого компьютера для ключа дона — перенос <c>MachineID</c> (Mac 1.1.15). Бот вшивает его в
/// подписанный ключ, и ключ работает только на этом компьютере: скопированный на другой компьютер ключ не подходит.
///
/// Номер — 32 знака SHA-256 от идентификатора Windows (<c>HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid</c>) с
/// приставкой плеера: сам идентификатор не передаётся и из номера не восстанавливается, у других программ номер другой.
/// </summary>
public static class MachineId
{
    /// <summary>null — идентификатора нет.</summary>
    public static string? Make(string? hardwareId)
    {
        var id = hardwareId?.Trim();
        return string.IsNullOrEmpty(id) ? null : Digest("dmp-machine:" + id.ToUpperInvariant());
    }

    public static bool IsValid(string? text) => text != null && Regex.IsMatch(text, "^[0-9a-f]{32}$");

    /// <summary>
    /// Номер этого компьютера. Идентификатора Windows нет (не Windows или реестр недоступен) — случайный номер,
    /// сохранённый в <paramref name="fallbackDirectory"/> (как запасной путь на Mac).
    /// </summary>
    public static string ForThisComputer(string fallbackDirectory) => Make(WindowsMachineGuid()) ?? Fallback(fallbackDirectory);

    private static string Digest(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));

    private static string? WindowsMachineGuid()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            // 64-битный вид реестра: у 32-битных программ на 64-битной Windows иначе другой раздел.
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return key?.GetValue("MachineGuid") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            AppLog.Warn($"Номер компьютера: реестр недоступен ({ex.GetType().Name})");
            return null;
        }
    }

    private static string Fallback(string directory)
    {
        var path = Path.Combine(directory, "machine.id");
        try
        {
            if (File.Exists(path) && File.ReadAllText(path).Trim() is { } stored && IsValid(stored)) return stored;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var made = Digest("dmp-machine-random:" + Guid.NewGuid());
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(path, made);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Warn($"Номер компьютера не сохранён: {ex.Message}"); }
        return made;
    }
}
