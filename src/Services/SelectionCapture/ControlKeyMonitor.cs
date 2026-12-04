using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace WinLens.Services.SelectionCapture;

/// <summary>
/// Detects a standalone Ctrl tap/release without consuming the key or registering
/// a global hotkey. Chords such as Ctrl+C and Ctrl+Shift+Y are ignored.
/// </summary>
public sealed class ControlKeyMonitor : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyUp = 0x0105;
    private const int VkControl = 0x11;
    private const int VkLControl = 0xA2;
    private const int VkRControl = 0xA3;
    private const uint LlkhfInjected = 0x10;

    private readonly Dispatcher _dispatcher;
    private HookProc? _hookProc;
    private IntPtr _hook;
    private int _leftControlDown;
    private int _rightControlDown;
    private int _chordUsed;
    private int _controlPressGeneration;
    private bool _disposed;

    public event Action? ControlHeld;
    public event Action? ControlTapped;

    public bool IsControlDown =>
        Volatile.Read(ref _leftControlDown) != 0 ||
        Volatile.Read(ref _rightControlDown) != 0;

    public bool IsStandaloneControlDown =>
        IsControlDown && Volatile.Read(ref _chordUsed) == 0;

    public ControlKeyMonitor(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public bool Start(out string? error)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ControlKeyMonitor));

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
                var data = Marshal.PtrToStructure<KeyboardHookData>(lParam);

                // Clipboard fallback synthesizes Ctrl+C. Ignore injected events so
                // our own copy operation cannot recursively trigger this monitor.
                if ((data.Flags & LlkhfInjected) == 0)
                {
                    int message = unchecked((int)wParam.ToInt64());
                    int virtualKey = unchecked((int)data.VirtualKey);
                    bool isDown = message is WmKeyDown or WmSysKeyDown;
                    bool isUp = message is WmKeyUp or WmSysKeyUp;

                    if (IsControlKey(virtualKey))
                    {
                        HandleControlKey(virtualKey, isDown, isUp);
                    }
                    else if (isDown && IsControlDown)
                    {
                        // A Ctrl combination is a normal application shortcut,
                        // not a request to open WinLens' selection action bar.
                        Interlocked.Exchange(ref _chordUsed, 1);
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

    private void HandleControlKey(int virtualKey, bool isDown, bool isUp)
    {
        ref int keyState = ref (virtualKey == VkRControl
            ? ref _rightControlDown
            : ref _leftControlDown);

        if (isDown)
        {
            if (Interlocked.Exchange(ref keyState, 1) == 0 &&
                !IsControlDownBeforeOtherKey())
            {
                Interlocked.Exchange(ref _chordUsed, 0);
                int generation = Interlocked.Increment(ref _controlPressGeneration);
                _ = NotifyControlHeldAsync(generation);
            }
            return;
        }

        if (!isUp)
            return;

        Interlocked.Exchange(ref keyState, 0);
        Interlocked.Increment(ref _controlPressGeneration);

        if (!IsControlDown && Interlocked.Exchange(ref _chordUsed, 0) == 0)
        {
            _dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_disposed)
                    ControlTapped?.Invoke();
            }), DispatcherPriority.Background);
        }
    }

    private async Task NotifyControlHeldAsync(int generation)
    {
        // A brief tap is handled on key-up. A sustained press gets an early chance
        // to reveal a selection already observed by UI Automation.
        await Task.Delay(220).ConfigureAwait(false);

        if (_disposed ||
            generation != Volatile.Read(ref _controlPressGeneration) ||
            !IsControlDown ||
            Volatile.Read(ref _chordUsed) != 0)
        {
            return;
        }

        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposed &&
                generation == Volatile.Read(ref _controlPressGeneration) &&
                IsControlDown &&
                Volatile.Read(ref _chordUsed) == 0)
            {
                ControlHeld?.Invoke();
            }
        }), DispatcherPriority.Background);
    }

    private bool IsControlDownBeforeOtherKey()
    {
        // At this point the new side is already marked down. If the other side was
        // down before it, preserve the chord state rather than resetting it.
        return Volatile.Read(ref _leftControlDown) != 0 &&
               Volatile.Read(ref _rightControlDown) != 0;
    }

    private static bool IsControlKey(int virtualKey) =>
        virtualKey is VkControl or VkLControl or VkRControl;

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
        ControlHeld = null;
        ControlTapped = null;
        Interlocked.Increment(ref _controlPressGeneration);
        Interlocked.Exchange(ref _leftControlDown, 0);
        Interlocked.Exchange(ref _rightControlDown, 0);
        Interlocked.Exchange(ref _chordUsed, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardHookData
    {
        public uint VirtualKey;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
