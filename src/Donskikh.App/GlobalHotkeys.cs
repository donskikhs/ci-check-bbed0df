using System.Runtime.InteropServices;
using Donskikh.Core;

namespace Donskikh.App;

/// <summary>
/// Глобальные горячие клавиши Windows (работают, когда плеер в фоне) — как <c>GlobalHotkeyService</c> на Mac.
/// Своё невидимое служебное окно в отдельном потоке получает WM_HOTKEY от RegisterHotKey. На других системах — ничего.
/// </summary>
public sealed class GlobalHotkeys : IDisposable
{
    private const int WmHotkey = 0x0312, WmApp = 0x8000, ModNoRepeat = 0x4000;
    private static readonly IntPtr HwndMessage = new(-3);
    private readonly Action<HotkeyAction> _onAction;
    private readonly Thread? _thread;
    private IntPtr _hwnd;
    private readonly ManualResetEventSlim _ready = new();
    private readonly object _gate = new();
    private readonly Dictionary<int, HotkeyAction> _registered = [];
    private IReadOnlyDictionary<HotkeyAction, KeyCombo> _pending = new Dictionary<HotkeyAction, KeyCombo>();
    private WndProc? _proc;

    /// <summary>Сочетания, которые не удалось занять (уже занято другой программой).</summary>
    public IReadOnlyList<HotkeyAction> Failed { get; private set; } = [];

    public GlobalHotkeys(Action<HotkeyAction> onAction)
    {
        _onAction = onAction;
        if (!OperatingSystem.IsWindows()) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "DONSKIKH hotkeys" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(2000);
    }

    /// <summary>Занять сочетания (прежние освобождаются).</summary>
    public void Apply(IReadOnlyDictionary<HotkeyAction, KeyCombo> bindings)
    {
        if (_hwnd == IntPtr.Zero) return;
        lock (_gate) _pending = bindings;
        PostMessage(_hwnd, WmApp, IntPtr.Zero, IntPtr.Zero);
    }

    private void Run()
    {
        // Своё имя класса у каждого экземпляра: с общим именем второе окно получило бы обработчик первого,
        // а после его закрытия Windows вызывала бы уже удалённый обработчик (падение процесса).
        var className = "DonskikhHotkeys-" + Guid.NewGuid().ToString("N");
        _proc = WindowProc;
        var cls = new WndClassEx { cbSize = (uint)Marshal.SizeOf<WndClassEx>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc), lpszClassName = className };
        RegisterClassEx(ref cls);
        var hwnd = CreateWindowEx(0, className, "", 0, 0, 0, 0, 0, HwndMessage, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        _hwnd = hwnd;
        _ready.Set();
        if (hwnd == IntPtr.Zero) return;
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
        foreach (var id in _registered.Keys) UnregisterHotKey(hwnd, id);
        _registered.Clear();
        DestroyWindow(hwnd);
        UnregisterClass(className, IntPtr.Zero);
        GC.KeepAlive(_proc);
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        // Исключение не должно уйти в Windows: это обрушило бы процесс.
        try { return Handle(hwnd, msg, wParam, lParam); }
        catch (Exception ex)
        {
            AppLog.Warn($"Горячие клавиши: {ex.Message}");
            return IntPtr.Zero;
        }
    }

    private IntPtr Handle(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmHotkey && _registered.TryGetValue((int)wParam, out var pressed))
        {
            try { _onAction(pressed); } catch (Exception ex) { AppLog.Warn($"Горячая клавиша: {ex.Message}"); }
            return IntPtr.Zero;
        }
        if (msg == WmApp)
        {
            foreach (var id in _registered.Keys) UnregisterHotKey(hwnd, id);
            _registered.Clear();
            IReadOnlyDictionary<HotkeyAction, KeyCombo> wanted;
            lock (_gate) wanted = _pending;
            var failed = new List<HotkeyAction>();
            var nextId = 1;
            foreach (var (action, combo) in wanted)
            {
                if (VirtualKey(combo.Key) is not { } vk) { failed.Add(action); continue; }
                var id = nextId++;
                if (RegisterHotKey(hwnd, id, (uint)combo.Modifiers | ModNoRepeat, vk)) _registered[id] = action;
                else failed.Add(action);
            }
            Failed = failed;
            if (failed.Count > 0) AppLog.Warn($"Горячие клавиши заняты другой программой: {string.Join(", ", failed)}");
            return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    /// <summary>Код клавиши Windows по имени Avalonia (буквы, цифры, F1–F24, стрелки, пробел и др.).</summary>
    public static uint? VirtualKey(string key)
    {
        if (key.Length == 1 && char.IsAsciiLetterUpper(key[0])) return key[0];
        if (key.Length == 2 && key[0] == 'D' && char.IsAsciiDigit(key[1])) return key[1];
        if (key.StartsWith("NumPad") && int.TryParse(key[6..], out var np) && np is >= 0 and <= 9) return (uint)(0x60 + np);
        if (key.Length >= 2 && key[0] == 'F' && int.TryParse(key[1..], out var f) && f is >= 1 and <= 24) return (uint)(0x6F + f);
        return key switch
        {
            "Space" => 0x20, "Left" => 0x25, "Up" => 0x26, "Right" => 0x27, "Down" => 0x28,
            "Home" => 0x24, "End" => 0x23, "PageUp" or "Prior" => 0x21, "PageDown" or "Next" => 0x22,
            "Insert" => 0x2D, "Delete" => 0x2E, "Back" => 0x08, "Return" or "Enter" => 0x0D, "Tab" => 0x09,
            "OemComma" => 0xBC, "OemPeriod" => 0xBE, "OemMinus" => 0xBD, "OemPlus" => 0xBB,
            "MediaPlayPause" => 0xB3, "MediaNextTrack" => 0xB0, "MediaPreviousTrack" => 0xB1, "MediaStop" => 0xB2,
            _ => null,
        };
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
        _hwnd = IntPtr.Zero;
    }

    // ── Win32 ──
    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WndClassEx cls);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string cls, IntPtr inst);
}
