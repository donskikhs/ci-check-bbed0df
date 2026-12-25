// Подпись обновлений Windows-версии (Ed25519) — пара к UpdateSignature в программе. Ключ — тот же, что у Mac
// («Инструменты/Подпись/update_ed25519.key», base64 32 байт; не в git). Использование:
//   dotnet run --project tools/UpdateSign -- generate <файл ключа>
//   dotnet run --project tools/UpdateSign -- public <файл ключа>
//   dotnet run --project tools/UpdateSign -- sign <файл ключа> <установщик.exe> <версия> <файл .sig>
//   dotnet run --project tools/UpdateSign -- verify <открытый ключ> <установщик.exe> <версия> <файл .sig>
using Donskikh.Core;

static int Fail(string text) { Console.Error.WriteLine(text); return 1; }
static byte[] LoadKey(string path) => Convert.FromBase64String(File.ReadAllText(path).Trim());

switch (args)
{
    case ["generate", var path]:
        if (File.Exists(path)) return Fail($"Ключ уже есть: {path} — не перезаписываю");
        var seed = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        File.WriteAllText(path, Convert.ToBase64String(seed) + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Console.WriteLine(UpdateSignature.PublicKeyOf(seed));
        return 0;
    case ["public", var path]:
        Console.WriteLine(UpdateSignature.PublicKeyOf(LoadKey(path)));
        return 0;
    case ["sign", var path, var setup, var version, var output]:
    {
        await using var input = File.OpenRead(setup);
        File.WriteAllText(output, Convert.ToBase64String(UpdateSignature.Sign(LoadKey(path), input, version)) + "\n");
        Console.WriteLine($"Подписано: {output}");
        return 0;
    }
    case ["verify", var publicKey, var setup, var version, var sig]:
    {
        await using var input = File.OpenRead(setup);
        if (!UpdateSignature.IsValid(input, version, File.ReadAllBytes(sig), publicKey)) return Fail("Подпись обновления НЕ сходится с ключом");
        Console.WriteLine("Подпись обновления сходится с ключом");
        return 0;
    }
    default:
        return Fail("Использование: generate <ключ> | public <ключ> | sign <ключ> <установщик> <версия> <.sig> | verify <открытый> <установщик> <версия> <.sig>");
}
