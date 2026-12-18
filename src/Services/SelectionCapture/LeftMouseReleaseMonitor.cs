using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace WinLens.Services.SelectionCapture;

/// <summary>
/// Reports global left-button releases with the process that owns the window under
/// the pointer. A caller can use this as a mouse-gesture fallback for applications
/// whose custom UI Automation document provider does not reliably deliver events
/// through the desktop-root subscription.
/// </summary>
public sealed class LeftMouseReleaseMonitor : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WmLButtonUp = 0x0202;
    private const uint GaRoot = 2;

    private readonly Dispatcher _dispatcher;
    private HookProc? _hookProc;
    private IntPtr _hook;
    private bool _disposed;

    public event Action<int, IntPtr, Point>? LeftButtonReleased;

    public LeftMouseReleaseMonitor(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public bool Start(out string? error)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(LeftMouseReleaseMonitor));

        if (_hook != IntPtr.Zero)
        {
            error = null;
            return true;
        }

        _hookProc = OnMouseHook;
        _hook = SetWindowsHookEx(WhMouseLl, _hookProc, GetModuleHandle(null), 0);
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

    private IntPtr OnMouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && wParam == (IntPtr)WmLButtonUp)
        {
            try
            {
                var data = Marshal.PtrToStructure<MouseHookData>(lParam);
                IntPtr window = WindowFromPoint(data.Point);
                if (window != IntPtr.Zero)
                {
                    IntPtr root = GetAncestor(window, GaRoot);
                    if (root == IntPtr.Zero)
                        root = window;

                    _ = GetWindowThreadProcessId(root, out uint processId);
                    if (processId != 0 && processId != (uint)Environment.ProcessId)
                    {
                        int pid = unchecked((int)processId);
                        var point = new Point(data.Point.X, data.Point.Y);
                        _dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (!_disposed)
                                LeftButtonReleased?.Invoke(pid, window, point);
                        }), DispatcherPriority.Background);
                    }
                }
            }
            catch
            {
                // A global hook must never throw back into the Windows input pipeline.
            }
        }

        return CallNextHookEx(_hook, code, wParam, lParam);
    }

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
        LeftButtonReleased = null;
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookData
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(
        int idHook, HookProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(
        IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
