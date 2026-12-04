using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using WinLens.Native;
using DRectangle = System.Drawing.Rectangle;

namespace WinLens.Views;

/// <summary>
/// Small, selection-adjacent translation window. Bounds supplied by UI Automation are
/// physical screen pixels; WindowPlacement keeps the popup correctly positioned across
/// mixed-DPI monitors.
/// </summary>
public sealed class SelectionTranslationWindow : Window
{
    private readonly Rect? _anchor;
    private readonly TextBlock _translation;
    private readonly TextBlock _status;
    private readonly Button _pinButton;
    private bool _pinned = true;

    public SelectionTranslationWindow(string sourceText, Rect? anchor)
    {
        _anchor = anchor;

        Title = "Selection translation";
        Width = 460;
        Height = 300;
        MinWidth = 340;
        MinHeight = 220;
        MaxHeight = 620;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false; // Keep the original application focused so later captures can still see its selection.
        Topmost = true;

        var root = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(248, 30, 34, 43)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 78, 86, 101)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(15),
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 4,
                Direction = 270,
                Opacity = 0.32
            }
        };

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Child = layout;

        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 12) };
        var closeButton = MakeButton("×", 32);
        closeButton.ToolTip = "Close";
        closeButton.Click += (_, _) => Close();
        DockPanel.SetDock(closeButton, Dock.Right);
        header.Children.Add(closeButton);

        _pinButton = MakeButton("Unpin", 66);
        _pinButton.ToolTip = "Toggle always on top";
        _pinButton.Click += (_, _) =>
        {
            _pinned = !_pinned;
            Topmost = _pinned;
            _pinButton.Content = _pinned ? "Unpin" : "Pin";
        };
        DockPanel.SetDock(_pinButton, Dock.Right);
        header.Children.Add(_pinButton);

        var title = new TextBlock
        {
            Text = "Selection translation",
            Foreground = Brushes.White,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(title);
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                DragMove();
        };
        layout.Children.Add(header);
        Grid.SetRow(header, 0);

        var sourceLabel = MakeLabel("SOURCE");
        layout.Children.Add(sourceLabel);
        Grid.SetRow(sourceLabel, 1);

        var sourceBox = new TextBox
        {
            Text = sourceText,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 84,
            MinHeight = 42,
            Padding = new Thickness(8),
            Margin = new Thickness(0, 5, 0, 10),
            Background = new SolidColorBrush(Color.FromArgb(255, 42, 47, 58)),
            Foreground = new SolidColorBrush(Color.FromRgb(218, 224, 235)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 71, 79, 94)),
            BorderThickness = new Thickness(1)
        };
        layout.RowDefinitions[1].Height = GridLength.Auto;
        var content = new StackPanel();
        content.Children.Add(sourceBox);
        var translationLabel = MakeLabel("TRANSLATION");
        content.Children.Add(translationLabel);

        _translation = new TextBlock
        {
            Text = "Translating…",
            Foreground = Brushes.White,
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap
        };
        var translationScroll = new ScrollViewer
        {
            Content = _translation,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 5, 0, 10)
        };
        content.Children.Add(translationScroll);
        Grid.SetRow(content, 2);
        layout.Children.Add(content);

        var footer = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 6, 0, 0) };
        _status = new TextBlock
        {
            Text = "Captured from the selected text",
            Foreground = new SolidColorBrush(Color.FromRgb(160, 170, 188)),
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        footer.Children.Add(_status);

        var copyTranslation = MakeButton("Copy translation", 112);
        copyTranslation.Click += (_, _) => CopyText(_translation.Text);
        DockPanel.SetDock(copyTranslation, Dock.Right);
        footer.Children.Add(copyTranslation);

        var copySource = MakeButton("Copy source", 88);
        copySource.Click += (_, _) => CopyText(sourceText);
        DockPanel.SetDock(copySource, Dock.Right);
        footer.Children.Add(copySource);

        Grid.SetRow(footer, 3);
        layout.Children.Add(footer);

        Content = root;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    public void SetTranslation(string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetTranslation(text));
            return;
        }

        _translation.Text = text;
        _status.Text = "Translation ready";
    }

    public void SetError(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetError(message));
            return;
        }

        _translation.Text = message;
        _status.Text = "Translation failed";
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

        var initialX = _anchor is Rect anchor
            ? (int)Math.Round(anchor.Right + 12)
            : (int)Math.Round(MousePositionFallback().X);
        var initialY = _anchor is Rect anchorY
            ? (int)Math.Round(anchorY.Top)
            : (int)Math.Round(MousePositionFallback().Y);

        // First move the window to the anchor's monitor. The following dispatcher pass
        // runs after WPF has processed any DPI change for that monitor.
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
                if (x + current.Width > area.Right)
                    x = (int)Math.Round(selected.Left - current.Width - 12);
                y = (int)Math.Round(selected.Top);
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

    private static Point MousePositionFallback()
    {
        return GetCursorPos(out var point)
            ? new Point(point.X + 12, point.Y + 12)
            : new Point(100, 100);
    }

    private static TextBlock MakeLabel(string text) => new()
    {
        Text = text,
        Foreground = new SolidColorBrush(Color.FromRgb(160, 170, 188)),
        FontSize = 9,
        FontWeight = FontWeights.Bold
    };

    private static Button MakeButton(string text, double width) => new()
    {
        Content = text,
        Width = width,
        Height = 27,
        Margin = new Thickness(4, 0, 0, 0),
        Padding = new Thickness(5, 2, 5, 2),
        FontSize = 10,
        Foreground = Brushes.White,
        Background = new SolidColorBrush(Color.FromRgb(55, 63, 77)),
        BorderBrush = new SolidColorBrush(Color.FromRgb(82, 91, 108)),
        BorderThickness = new Thickness(1),
        Cursor = Cursors.Hand
    };

    private void CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
            _status.Text = "Copied to clipboard";
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            _status.Text = "Clipboard is busy; try again";
        }
    }
}
