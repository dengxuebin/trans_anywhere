using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WinLens.Native;
using WinLens.Services.SelectionCapture;
using DRectangle = System.Drawing.Rectangle;

namespace WinLens.Views;

/// <summary>
/// Non-activating action bar shown next to a native text selection. It carries the
/// captured selection so clicking an action does not depend on the source app retaining focus.
/// </summary>
public sealed class SelectionActionWindow : Window
{
    private readonly Rect? _anchor;

    public SelectionCaptureResult Selection { get; }

    public event Action<SelectionCaptureResult>? TranslateRequested;
    public event Action<SelectionCaptureResult>? DictionaryLookupRequested;

    public SelectionActionWindow(SelectionCaptureResult selection)
    {
        Selection = selection ?? throw new ArgumentNullException(nameof(selection));
        _anchor = selection.Bounds;

        Title = "WinLens selection actions";
        Width = 202;
        Height = 46;
        MinWidth = 202;
        MinHeight = 46;
        MaxWidth = 202;
        MaxHeight = 46;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        // Keep this as a normal opaque HWND. A layered WPF window can fail during
        // HwndSource initialization on some DPI / graphics configurations, taking
        // the entire tray process down exactly when a selection is published.
        AllowsTransparency = false;
        Background = new SolidColorBrush(Color.FromRgb(30, 34, 43));
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;

        var root = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(250, 30, 34, 43)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 68, 79, 97)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(5)
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var translate = MakeButton("paragraphs", 94, primary: true);
        translate.ToolTip = "Translate the selected paragraph or text";
        translate.Click += (_, _) =>
        {
            var captured = Selection;
            SelectionCaptureDiagnostics.Write(
                $"action-popup: paragraphs clicked; pid={captured.ProcessId}; length={captured.Text.Length}");
            Close();
            Dispatcher.BeginInvoke(DispatcherPriority.Normal,
                new Action(() => TranslateRequested?.Invoke(captured)));
        };
        actions.Children.Add(translate);

        var lookup = MakeButton("words", 76);
        lookup.ToolTip = "Look up the selected word";
        lookup.Click += (_, _) =>
        {
            var captured = Selection;
            SelectionCaptureDiagnostics.Write(
                $"action-popup: words clicked; pid={captured.ProcessId}; length={captured.Text.Length}");
            Close();
            Dispatcher.BeginInvoke(DispatcherPriority.Normal,
                new Action(() => DictionaryLookupRequested?.Invoke(captured)));
        };
        actions.Children.Add(lookup);

        root.Child = actions;
        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    public void ShowNearSelection()
    {
        SelectionCaptureDiagnostics.Write(
            $"action-popup: Show begin; pid={Selection.ProcessId}; source={Selection.Source}; " +
            $"length={Selection.Text.Length}; hasBounds={_anchor is not null}");

        try
        {
            Show();
            SelectionCaptureDiagnostics.Write("action-popup: Show returned; scheduling position");
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                try
                {
                    PositionNearSelection();
                }
                catch (Exception ex)
                {
                    SelectionCaptureDiagnostics.Write(
                        $"action-popup position callback failed: {ex.GetType().FullName}: {ex.Message}" +
                        $"{Environment.NewLine}{ex.StackTrace}");
                }
            }));
        }
        catch (Exception ex)
        {
            SelectionCaptureDiagnostics.Write(
                $"action-popup Show failed: {ex.GetType().FullName}: {ex.Message}" +
                $"{Environment.NewLine}{ex.StackTrace}");
            throw;
        }
    }

    private void PositionNearSelection()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || !IsVisible)
                return;

            Point fallback = MousePositionFallback();
            int initialX = _anchor is Rect anchor
                ? (int)Math.Round(anchor.Left)
                : (int)Math.Round(fallback.X + 12);
            int initialY = _anchor is Rect anchorY
                ? (int)Math.Round(anchorY.Bottom + 8)
                : (int)Math.Round(fallback.Y + 12);

            // Move to the selection's monitor first, then clamp using physical-pixel bounds.
            WindowPlacement.MoveTo(hwnd, initialX, initialY);
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                try
                {
                    if (!IsVisible || hwnd == IntPtr.Zero)
                        return;

                    var bounds = WindowPlacement.BoundsOf(hwnd);
                    var work = WindowPlacement.WorkAreaOf(hwnd);
                    if (bounds is not DRectangle current || work is not DRectangle area)
                        return;

                    int x = initialX;
                    int y = initialY;

                    if (_anchor is Rect selected)
                    {
                        x = (int)Math.Round(selected.Left);
                        y = (int)Math.Round(selected.Bottom + 8);
                        if (y + current.Height > area.Bottom)
                            y = (int)Math.Round(selected.Top - current.Height - 8);
                    }

                    x = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - current.Width));
                    y = Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - current.Height));
                    WindowPlacement.MoveTo(hwnd, x, y);
                }
                catch (Exception ex)
                {
                    SelectionCaptureDiagnostics.Write(
                        $"action-popup clamp callback failed: {ex.GetType().FullName}: {ex.Message}" +
                        $"{Environment.NewLine}{ex.StackTrace}");
                }
            }));
        }
        catch (Exception ex)
        {
            SelectionCaptureDiagnostics.Write(
                $"action-popup positioning failed: {ex.GetType().FullName}: {ex.Message}" +
                $"{Environment.NewLine}{ex.StackTrace}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    private static Point MousePositionFallback() =>
        GetCursorPos(out var point)
            ? new Point(point.X, point.Y)
            : new Point(100, 100);

    private static Button MakeButton(string text, double width, bool primary = false) => new()
    {
        Content = text,
        Width = width,
        Height = 30,
        Margin = new Thickness(3, 0, 3, 0),
        Padding = new Thickness(6, 2, 6, 2),
        FontSize = 10,
        FontWeight = FontWeights.SemiBold,
        Foreground = Brushes.White,
        Background = new SolidColorBrush(primary
            ? Color.FromRgb(57, 104, 171)
            : Color.FromRgb(55, 63, 77)),
        BorderBrush = new SolidColorBrush(primary
            ? Color.FromRgb(74, 124, 193)
            : Color.FromRgb(82, 91, 108)),
        BorderThickness = new Thickness(1),
        Cursor = System.Windows.Input.Cursors.Hand,
        Focusable = false
    };
}
