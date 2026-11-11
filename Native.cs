using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ZpLightWidget;

internal static class Native
{
    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProc, IntPtr min, IntPtr max);

    // 64-бітні імена (застосунок завжди x64)
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x00000020L; // мишка проходить крізь вікно
    private const long WS_EX_NOACTIVATE = 0x08000000L;  // вікно не забирає фокус

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public const uint MOD_ALT = 0x1;
    public const uint MOD_CONTROL = 0x2;

    /** Ігровий режим: усі кліки — повз віджет, вікно не перехоплює фокус. */
    public static void SetClickThrough(IntPtr hwnd, bool on)
    {
        if (hwnd == IntPtr.Zero) return;
        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        long mask = WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
        long next = on ? (ex | mask) : (ex & ~mask);
        if (next != ex) SetWindowLongPtr(hwnd, GWL_EXSTYLE, (IntPtr)next);
    }

    public static bool TryRegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk) =>
        RegisterHotKey(hwnd, id, modifiers, vk);

    public static void UnregisterHotKeyId(IntPtr hwnd, int id)
    {
        try { UnregisterHotKey(hwnd, id); } catch { /* вже знято */ }
    }

    /** Вигнує рідко вживані сторінки (JIT-метадані тощо) з фізичної пам'яті. */
    public static void TrimWorkingSet()
    {
        try
        {
            using var p = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(p.Handle, (IntPtr)(-1), (IntPtr)(-1));
        }
        catch { /* не критично */ }
    }
}
