using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Ход трека на значке плеера в панели задач (отчёт 6ec836). Цвет задаёт Windows: играет — зелёный (в Windows 11 синий), пауза — жёлтый.
/// Обращение к панели — только когда полоса сдвинулась на шаг, и изредка повтором: значок при смене вида плеера новый.
/// </summary>
internal sealed class TaskbarProgress
{
    internal enum State { None = 0, Playing = 2, Paused = 8 }

    internal const int Steps = 200;
    private static readonly TimeSpan Repeat = TimeSpan.FromSeconds(2);

    /// <summary>Показывать ли (Настройки → Оформление).</summary>
    public static bool Enabled { get; set; } = UiSettings.Load().TaskbarProgress;

    private readonly Action<nint, State, int> _set;
    private (nint Window, State State, int Step) _last;
    private long _lastAt = long.MinValue / 2;
    private bool _failed;

    public TaskbarProgress(Action<nint, State, int>? set = null)
    {
        _set = set ?? (OperatingSystem.IsWindows() ? SetOnWindows : (_, _, _) => { });
        _failed = set == null && !OperatingSystem.IsWindows();
    }

    public static (State State, int Step) For(bool loaded, bool playing, TimeSpan position, TimeSpan duration)
    {
        if (!Enabled || !loaded || duration <= TimeSpan.Zero) return (State.None, 0);
        // Нулевую полосу Windows не рисует — с начала трека виден хотя бы один шаг.
        var step = Math.Clamp((int)(position / duration * Steps), 1, Steps);
        return (playing ? State.Playing : State.Paused, step);
    }

    public void Update(Window window, bool loaded, bool playing, TimeSpan position, TimeSpan duration)
    {
        if (_failed) return;
        var (state, step) = For(loaded, playing, position, duration);
        if (state == State.None && _last.State == State.None) return;
        Show(window.TryGetPlatformHandle()?.Handle ?? 0, state, step, Environment.TickCount64);
    }

    internal void Show(nint window, State state, int step, long now)
    {
        if (window == 0 || _last == (window, state, step) && now - _lastAt < Repeat.TotalMilliseconds) return;
        _last = (window, state, step);
        _lastAt = now;
        try { _set(window, state, step); }
        catch (Exception ex)
        {
            _failed = true; // нет панели задач (другая оболочка) — больше не пробовать
            AppLog.Warn($"Ход трека на панели задач недоступен: {ex.Message}");
        }
    }

    private ITaskbarList3? _taskbar;

    [SupportedOSPlatform("windows")]
    private void SetOnWindows(nint window, State state, int step)
    {
        if (_taskbar == null)
        {
            var type = Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-958A-006097C9A090"), throwOnError: true)!;
            var taskbar = (ITaskbarList3)Activator.CreateInstance(type)!;
            Marshal.ThrowExceptionForHR(taskbar.HrInit());
            _taskbar = taskbar;
        }
        // Ответ не проверяется: значка в этот миг может не быть (окно прячется) — следующий шаг поставит полосу.
        _taskbar.SetProgressState(window, (int)state);
        if (state != State.None) _taskbar.SetProgressValue(window, (ulong)step, Steps);
    }

    // Порядок методов — таблица вызовов COM (shobjidl_core.h): менять нельзя.
    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(nint window);
        [PreserveSig] int DeleteTab(nint window);
        [PreserveSig] int ActivateTab(nint window);
        [PreserveSig] int SetActiveAlt(nint window);
        [PreserveSig] int MarkFullscreenWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        [PreserveSig] int SetProgressValue(nint window, ulong completed, ulong total);
        [PreserveSig] int SetProgressState(nint window, int flags);
    }
}
