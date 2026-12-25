namespace Donskikh.Core;

/// <summary>
/// Сетевой путь Windows (\\сервер\…, \\?\UNC\…, \\.\UNC\…, \\?\GLOBALROOT\…, путь NT \??\UNC\…): обращение к нему
/// отдаёт чужому серверу вход Windows — такие пути плеер сам не открывает. Пути устройства локальные, только если
/// дальше буква диска (\\?\C:\…). Аудит 08.12.
/// </summary>
public static class NetworkPath
{
    public static bool IsNetwork(string path)
    {
        var p = path.Replace('/', '\\');
        if (p.StartsWith(@"\??\", StringComparison.Ordinal)) p = @"\\?\" + p[4..];
        if (!p.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal))
            return !(p.Length >= 7 && char.IsAsciiLetter(p[4]) && p[5] == ':' && p[6] == '\\');
        return true;
    }
}
