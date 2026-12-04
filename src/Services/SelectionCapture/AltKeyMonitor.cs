using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;

namespace WinLens.Services.SelectionCapture;

/// <summary>
/// Observes an Alt key press without consuming it. This lets WinLens reveal its
/// selection actions on demand without registering Alt as a system-wide hotkey.
/// </summary>
public sealed class AltKeyMonitor : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyUp = 0x0105;
    private const int VkMenu = 0x12;
    private const int VkLMenu = 0xA4;
    private const int VkRMenu = 0xA5;
    private const int VkControl = 0x11;

    private readonly Dispatcher _dispatcher;
    private HookProc? _hookProc;
    private IntPtr _hook;
    private int _altIsDown;
    private bool _disposed;

    public event Action? AltPressed;

    public AltKeyMonitor(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public bool Start(out string? error)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(AltKeyMonitor));

        if (_hook != IntPtr.Zero)
        {
            error = null;
            return true;
        }

        _hookProc = OnKeyboardHook;
        _hook = SetWindowsHookEx(WhKeyboardLl, _hookProc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
        {
            error = new System.ComponentModel.Win32Exception(
                Marshal.GetLastWin32Error()).Message;
            _hookProc = null;
            return false;
        }

        error = null;
        return true;
    }

    private IntPtr OnKeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0)
            {
                int message = unchecked((int)wParam.ToInt64());
                int virtualKey = Marshal.ReadInt32(lParam);

                if (IsAltKey(virtualKey))
                {
                    if (message == WmKeyUp || message == WmSysKeyUp)
                    {
                        Interlocked.Exchange(ref _altIsDown, 0);
                    }
                    else if ((message == WmKeyDown || message == WmSysKeyDown) &&
                             Interlocked.Exchange(ref _altIsDown, 1) == 0)
                    {
                        // AltGr is commonly reported as Ctrl+Right-Alt. Do not treat it
                        // as the WinLens reveal gesture or interfere with text entry.
                        if ((GetAsyncKeyState(VkControl) & 0x8000) == 0)
                        {
                            _dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (!_disposed)
                                    AltPressed?.Invoke();
                            }), DispatcherPriority.Background);
                        }
                    }
                }
            }
        }
        catch
        {
            // A low-level keyboard hook must never throw into the Windows input chain.
        }

        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private static bool IsAltKey(int virtualKey) =>
        virtualKey is VkMenu or VkLMenu or VkRMenu;

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }

        _hookProc = null;
        AltPressed = null;
        Interlocked.Exchange(ref _altIsDown, 0);
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(
        int idHook, HookProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(
        IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
