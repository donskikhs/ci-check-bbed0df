using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Donskikh.Core;

/// <summary>
/// Память компьютера и плеера. Когда её не хватает, Windows переносит программы в файл подкачки — отсюда обрывы звука и
/// «не отвечает» (отчёт fdbe48: 98 % памяти, диск 100 %). В журнале и отчёте должно быть видно, так ли это.
/// </summary>
/// <param name="Total">Всего памяти, байт.</param>
/// <param name="Available">Свободно сейчас, байт.</param>
/// <param name="Player">Занято плеером, байт.</param>
public readonly record struct MemoryState(long Total, long Available, long Player)
{
    /// <summary>Подмена для тестов.</summary>
    public static Func<MemoryState?>? ForTest;

    /// <summary>null — узнать нельзя (не Windows или система не ответила).</summary>
    public static MemoryState? Read()
    {
        if (ForTest is { } fake) return fake();
        if (!OperatingSystem.IsWindows()) return null;
        var status = new Status { Length = (uint)Marshal.SizeOf<Status>() };
        if (!GlobalMemoryStatusEx(ref status)) return null;
        return new((long)status.TotalPhysical, (long)status.AvailablePhysical, PlayerBytes());
    }

    private static long PlayerBytes()
    {
        try { using var p = Process.GetCurrentProcess(); return p.PrivateMemorySize64; }
        catch (Exception) { return 0; }
    }

    /// <summary>Одной строкой для журнала и отчёта.</summary>
    public string Describe() => string.Format(CultureInfo.InvariantCulture,
        "плеер {0} МБ, свободно {1} из {2} МБ", Player >> 20, Available >> 20, Total >> 20);

    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref Status status);
}
