using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinLens.Native;
using WinLens.Services.Dictionary;
using DRectangle = System.Drawing.Rectangle;

namespace WinLens.Views;

/// <summary>
/// Compact lookup window with the licensed Merriam-Webster API result and a
/// direct hand-off to the official Longman online dictionary. Longman content
/// is not scraped or copied into the application.
/// </summary>
public sealed class DictionaryLookupWindow : Window
{
    private const string MerriamWebsterLogoUrl =
        "https://dictionaryapi.com/images/info/branding-guidelines/MWLogo_LightBG_120x120_2x.png";

    private readonly string _term;
    private readonly string? _apiKey;
    private readonly Rect? _anchor;
    private readonly StackPanel _resultPanel;
    private readonly TextBlock _status;
    private readonly TextBlock _longmanStatus;
    private readonly TextBlock _longmanUrl;
    private readonly Button _pinButton;
    private bool _pinned = true;

    public DictionaryLookupWindow(string term, Rect? anchor, string? merriamWebsterApiKey)
    {
        _term = (term ?? "").Trim();
        _anchor = anchor;
        _apiKey = merriamWebsterApiKey;

        Title = $"Dictionary — {_term}";
        Width = 580;
        Height = 520;
        MinWidth = 420;
        MinHeight = 340;
        MaxHeight = 760;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;

        var root = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(250, 30, 34, 43)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 78, 86, 101)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(15)
        };

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Child = layout;

        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 12) };
        var close = MakeButton("×", 32);
        close.ToolTip = "Close";
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);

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

        var heading = new TextBlock
        {
            Text = $"Dictionary lookup  ·  {_term}",
            Foreground = Brushes.White,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(heading);
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                DragMove();
        };
        layout.Children.Add(header);
        Grid.SetRow(header, 0);

        var tabs = new TabControl
        {
            Background = new SolidColorBrush(Color.FromRgb(37, 42, 53)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(72, 81, 97)),
            Foreground = Brushes.White
        };

        var mwContent = new StackPanel { Margin = new Thickness(12) };
        var brandRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 12) };
        var logo = new Image { Width = 56, Height = 56, Margin = new Thickness(0, 0, 12, 0) };
        try
        {
            // Official unmodified asset required by Merriam-Webster's API branding rules.
            logo.Source = new BitmapImage(new Uri(MerriamWebsterLogoUrl));
        }
        catch
        {
            // The online dictionary remains usable if the logo host is temporarily unavailable.
        }
        DockPanel.SetDock(logo, Dock.Left);
        brandRow.Children.Add(logo);

        var brandText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        brandText.Children.Add(new TextBlock
        {
            Text = "Merriam-Webster's Collegiate® Dictionary",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap
        });
        brandText.Children.Add(new TextBlock
        {
            Text = "Definitions and audio pronunciations from the official API",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(168, 178, 195)),
            TextWrapping = TextWrapping.Wrap
        });
        brandRow.Children.Add(brandText);
        mwContent.Children.Add(brandRow);

        _status = new TextBlock
        {
            Text = "Looking up…",
            Foreground = new SolidColorBrush(Color.FromRgb(190, 199, 215)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 10)
        };
        mwContent.Children.Add(_status);

        _resultPanel = new StackPanel();
        mwContent.Children.Add(_resultPanel);

        var mwTab = new TabItem { Header = "Merriam-Webster" };
        mwTab.Content = new ScrollViewer
        {
            Content = mwContent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        tabs.Items.Add(mwTab);

        var longmanContent = new StackPanel { Margin = new Thickness(18), VerticalAlignment = VerticalAlignment.Top };
        longmanContent.Children.Add(new TextBlock
        {
            Text = "Longman Dictionary of Contemporary English",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });
        _longmanStatus = new TextBlock
        {
            Text = "Open the selected headword in Pearson's official Longman online dictionary.",
            Foreground = new SolidColorBrush(Color.FromRgb(194, 203, 217)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        longmanContent.Children.Add(_longmanStatus);

        _longmanUrl = new TextBlock
        {
            Text = BuildLongmanUrl(),
            Foreground = new SolidColorBrush(Color.FromRgb(128, 183, 255)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        longmanContent.Children.Add(_longmanUrl);

        var openLongman = MakeButton("Open official Longman entry", 200);
        openLongman.Height = 34;
        openLongman.HorizontalAlignment = HorizontalAlignment.Left;
        openLongman.Click += (_, _) => OpenUrl(BuildLongmanUrl());
        longmanContent.Children.Add(openLongman);

        longmanContent.Children.Add(new TextBlock
        {
            Text = "Note: Pearson does not publish a public third-party Longman dictionary API in its developer materials. WinLens therefore opens the official entry and does not scrape or redistribute Longman definitions. In-app Longman definitions would require a licensed data feed or written permission.",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(158, 169, 187)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 18, 0, 0)
        });

        var longmanTab = new TabItem { Header = "Longman" };
        longmanTab.Content = new ScrollViewer
        {
            Content = longmanContent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        tabs.Items.Add(longmanTab);

        layout.Children.Add(tabs);
        Grid.SetRow(tabs, 1);

        var footer = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 12, 0, 0) };
        var copy = MakeButton("Copy word", 86);
        copy.Click += (_, _) => CopyTerm();
        DockPanel.SetDock(copy, Dock.Right);
        footer.Children.Add(copy);

        var source = new TextBlock
        {
            Text = "Ctrl+Shift+D  ·  Word or short phrase",
            Foreground = new SolidColorBrush(Color.FromRgb(150, 161, 180)),
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        footer.Children.Add(source);
        layout.Children.Add(footer);
        Grid.SetRow(footer, 2);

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

    public async Task LoadEntryAsync()
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            _status.Text = "To enable the in-app Merriam-Webster lookup, add your Collegiate Dictionary API key in WinLens Settings.";
            _resultPanel.Children.Clear();
            var register = MakeButton("Register for a Merriam-Webster API key", 250);
            register.Height = 34;
            register.HorizontalAlignment = HorizontalAlignment.Left;
            register.Click += (_, _) => OpenUrl("https://www.dictionaryapi.com/register/index");
            _resultPanel.Children.Add(register);
            return;
        }

        try
        {
            _status.Text = "Looking up…";
            var provider = new MerriamWebsterDictionaryProvider();
            var result = await provider.LookupAsync(_term, _apiKey);
            RenderResult(result);
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
            _resultPanel.Children.Clear();
            var openOnline = MakeButton("Open Merriam-Webster online", 210);
            openOnline.Height = 34;
            openOnline.HorizontalAlignment = HorizontalAlignment.Left;
            openOnline.Click += (_, _) => OpenUrl(
                "https://www.merriam-webster.com/dictionary/" + Uri.EscapeDataString(_term));
            _resultPanel.Children.Add(openOnline);
        }
    }

    public void ShowNearSelection()
    {
        Show();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(PositionNearSelection));
    }

    private void RenderResult(DictionaryLookupResponse result)
    {
        _resultPanel.Children.Clear();

        if (result.Entries.Count == 0)
        {
            _status.Text = result.Suggestions.Count > 0
                ? "No exact entry was found. Did you mean:"
                : "No entry was found for this selection.";

            foreach (var suggestion in result.Suggestions.Take(8))
            {
                var button = MakeButton(suggestion, Math.Min(260, Math.Max(90, suggestion.Length * 9)));
                button.HorizontalAlignment = HorizontalAlignment.Left;
                button.Margin = new Thickness(0, 3, 0, 3);
                button.Click += async (_, _) =>
                {
                    _resultPanel.Children.Clear();
                    var replacement = new MerriamWebsterDictionaryProvider();
                    try
                    {
                        _status.Text = $"Looking up {suggestion}…";
                        RenderResult(await replacement.LookupAsync(suggestion, _apiKey!));
                    }
                    catch (Exception ex)
                    {
                        _status.Text = ex.Message;
                    }
                };
                _resultPanel.Children.Add(button);
            }
            return;
        }

        _status.Text = $"Found {result.Entries.Count} dictionary entr{(result.Entries.Count == 1 ? "y" : "ies")}.";

        int entryIndex = 0;
        foreach (var entry in result.Entries)
        {
            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(43, 49, 62)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(68, 78, 94)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 0, 0, 10)
            };
            var body = new StackPanel();
            var heading = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            heading.Children.Add(new TextBlock
            {
                Text = entry.Headword,
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                Margin = new Thickness(0, 0, 10, 0)
            });
            if (!string.IsNullOrWhiteSpace(entry.PartOfSpeech))
                heading.Children.Add(MutedText(entry.PartOfSpeech, 12));
            body.Children.Add(heading);

            if (!string.IsNullOrWhiteSpace(entry.Pronunciation))
            {
                var pronunciation = new WrapPanel { Margin = new Thickness(0, 5, 0, 8) };
                pronunciation.Children.Add(MutedText("/" + entry.Pronunciation + "/", 13));
                if (!string.IsNullOrWhiteSpace(entry.AudioUrl))
                {
                    var audio = MakeButton("Play audio", 80);
                    audio.Height = 25;
                    audio.Margin = new Thickness(10, 0, 0, 0);
                    audio.Click += (_, _) => OpenUrl(entry.AudioUrl!);
                    pronunciation.Children.Add(audio);
                }
                body.Children.Add(pronunciation);
            }

            int definitionIndex = 0;
            foreach (var definition in entry.Definitions)
            {
                definitionIndex++;
                var def = new TextBlock
                {
                    Text = $"{definitionIndex}. {definition}",
                    Foreground = new SolidColorBrush(Color.FromRgb(231, 235, 243)),
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 3)
                };
                body.Children.Add(def);
            }

            if (entry.Examples.Count > 0)
            {
                body.Children.Add(new TextBlock
                {
                    Text = "Examples",
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(171, 191, 221)),
                    Margin = new Thickness(0, 10, 0, 3)
                });
                foreach (var example in entry.Examples)
                {
                    body.Children.Add(new TextBlock
                    {
                        Text = "“" + example + "”",
                        FontSize = 12,
                        FontStyle = FontStyles.Italic,
                        Foreground = new SolidColorBrush(Color.FromRgb(200, 207, 220)),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 2, 0, 2)
                    });
                }
            }

            card.Child = body;
            _resultPanel.Children.Add(card);
            entryIndex++;
        }

        _status.Text += "  Source: Merriam-Webster's Collegiate® Dictionary.";
    }

    private string BuildLongmanUrl()
    {
        var slug = string.Join("-", _term.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
        return "https://www.ldoceonline.com/dictionary/" + Uri.EscapeDataString(slug);
    }

    private static TextBlock MutedText(string text, double size) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = new SolidColorBrush(Color.FromRgb(164, 177, 198)),
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Button MakeButton(string text, double width) => new()
    {
        Content = text,
        Width = width,
        Height = 27,
        Margin = new Thickness(4, 0, 0, 0),
        Padding = new Thickness(6, 2, 6, 2),
        FontSize = 10.5,
        Foreground = Brushes.White,
        Background = new SolidColorBrush(Color.FromRgb(55, 63, 77)),
        BorderBrush = new SolidColorBrush(Color.FromRgb(82, 91, 108)),
        BorderThickness = new Thickness(1),
        Cursor = Cursors.Hand
    };

    private void PositionNearSelection()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var fallback = MousePositionFallback();
        int initialX = _anchor is Rect anchor ? (int)Math.Round(anchor.Right + 12) : (int)Math.Round(fallback.X);
        int initialY = _anchor is Rect anchorY ? (int)Math.Round(anchorY.Top) : (int)Math.Round(fallback.Y);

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
    private struct NativePoint { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    private static Point MousePositionFallback() =>
        GetCursorPos(out var point) ? new Point(point.X + 12, point.Y + 12) : new Point(100, 100);

    private void CopyTerm()
    {
        try { Clipboard.SetText(_term); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }
}
