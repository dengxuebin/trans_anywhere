using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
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
        Width = 390;
        Height = 54;
        MinWidth = 390;
        MinHeight = 54;
        MaxWidth = 390;
        MaxHeight = 54;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;

        var root = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(250, 30, 34, 43)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 78, 86, 101)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7),
            Effect = new DropShadowEffect
            {
                BlurRadius = 16,
                ShadowDepth = 3,
                Direction = 270,
                Opacity = 0.30
            }
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var translate = MakeButton("Translate selection", 158);
        translate.Click += (_, _) =>
        {
            var captured = Selection;
            Close();
            TranslateRequested?.Invoke(captured);
        };
        actions.Children.Add(translate);

        var lookup = MakeButton("Look up selected word", 178);
        lookup.Click += (_, _) =>
        {
            var captured = Selection;
            Close();
            DictionaryLookupRequested?.Invoke(captured);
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
        Show();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(PositionNearSelection));
    }

    private void PositionNearSelection()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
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
        }));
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

    private static Button MakeButton(string text, double width) => new()
    {
        Content = text,
        Width = width,
        Height = 36,
        Margin = new Thickness(3, 0, 3, 0),
        Padding = new Thickness(7, 3, 7, 3),
        FontSize = 11,
        FontWeight = FontWeights.SemiBold,
        Foreground = Brushes.White,
        Background = new SolidColorBrush(Color.FromRgb(55, 63, 77)),
        BorderBrush = new SolidColorBrush(Color.FromRgb(82, 91, 108)),
        BorderThickness = new Thickness(1),
        Cursor = System.Windows.Input.Cursors.Hand,
        Focusable = false
    };
}
