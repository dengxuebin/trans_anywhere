using System;
using System.Diagnostics;
using System.IO;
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
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using WinLens.Native;
using WinLens.Services.Dictionary;
using DRectangle = System.Drawing.Rectangle;

namespace WinLens.Views;

/// <summary>
/// Dictionary popup with Merriam-Webster's Collegiate Dictionary / Thesaurus
/// and the free Open Dictionary API, which publishes Wiktionary data.
/// </summary>
public sealed class DictionaryLookupWindow : Window
{
    private const string MerriamWebsterLogoUrl =
        "https://dictionaryapi.com/images/info/branding-guidelines/MWLogo_LightBG_120x120_2x.png";

    private static readonly Brush MainText = new SolidColorBrush(Color.FromRgb(231, 235, 243));
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(164, 177, 198));
    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(171, 191, 221));

    private readonly string _term;
    private readonly string? _apiKey;
    private readonly string? _thesaurusKey;
    private readonly Rect? _anchor;
    private readonly StackPanel _resultPanel;
    private readonly TextBlock _status;
    private readonly StackPanel _thesaurusPanel;
    private readonly TextBlock _thesaurusStatus;
    private readonly StackPanel _openDictionaryPanel;
    private readonly TextBlock _openDictionaryStatus;
    private readonly OpenDictionaryProvider _openDictionaryProvider = new();
    private readonly WebView2 _merriamWebView;
    private readonly TextBox _webAddressBox;
    private readonly TextBlock _webStatus;
    private readonly Button _pinButton;
    private bool _merriamWebViewReady;
    private bool _merriamWebViewInitializing;
    private bool _pinned = true;

    public DictionaryLookupWindow(
        string term,
        Rect? anchor,
        string? merriamWebsterApiKey,
        string? merriamWebsterThesaurusApiKey,
        string? captureSource = null)
    {
        _term = (term ?? "").Trim();
        _anchor = anchor;
        _apiKey = merriamWebsterApiKey;
        _thesaurusKey = merriamWebsterThesaurusApiKey;
        _merriamWebView = new WebView2
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            AllowExternalDrop = false
        };
        _webAddressBox = new TextBox
        {
            Text = BuildMerriamWebsterUrl(),
            MinWidth = 170,
            Width = 290,
            Height = 30,
            Padding = new Thickness(7, 4, 7, 4),
            VerticalContentAlignment = VerticalAlignment.Center,
            Foreground = MainText,
            Background = new SolidColorBrush(Color.FromRgb(43, 49, 62)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(82, 91, 108))
        };
        _webStatus = new TextBlock
        {
            Text = "选择“韦氏官网”标签后，将在这里加载 Merriam-Webster 官方页面。",
            Foreground = Muted,
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, 5, 4, 0)
        };

        Title = $"Dictionary — {_term}";
        Width = 640;
        Height = 650;
        MinWidth = 460;
        MinHeight = 360;
        MaxHeight = 860;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        // A layered transparent WPF window can interfere with an embedded browser's
        // HWND rendering and hit testing. Keep this lookup popup opaque so WebView2
        // can render and receive input reliably.
        AllowsTransparency = false;
        Background = new SolidColorBrush(Color.FromRgb(30, 34, 43));
        ShowInTaskbar = false;
        ShowActivated = true;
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
            Text = "Full dictionary entry from the official API",
            FontSize = 11,
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap
        });
        brandRow.Children.Add(brandText);
        mwContent.Children.Add(brandRow);

        _status = new TextBlock
        {
            Text = "Looking up…",
            Foreground = new SolidColorBrush(Color.FromRgb(190, 199, 215)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 10),
            ToolTip = "Selection source: " + (captureSource switch
            {
                "clipboard-copy-selection" => "Clipboard copy",
                "uia-text-selection" => "Windows UI Automation",
                _ => "Unknown"
            })
        };
        mwContent.Children.Add(_status);

        // The Dictionary tab contains only Collegiate Dictionary entry content.
        // Thesaurus results are displayed exclusively in the separate Thesaurus tab.
        _resultPanel = new StackPanel();
        mwContent.Children.Add(_resultPanel);

        var mwTab = new TabItem { Header = "韦氏词典" };
        mwTab.Content = new ScrollViewer
        {
            Content = mwContent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        tabs.Items.Add(mwTab);

        var thesaurusContent = new StackPanel { Margin = new Thickness(12) };
        var thesaurusHeader = new TextBlock
        {
            Text = "Merriam-Webster's Collegiate® Thesaurus",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 8)
        };
        thesaurusContent.Children.Add(thesaurusHeader);

        _thesaurusStatus = new TextBlock
        {
            Text = "Looking up synonyms and antonyms…",
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 10)
        };
        thesaurusContent.Children.Add(_thesaurusStatus);
        _thesaurusPanel = new StackPanel();
        thesaurusContent.Children.Add(_thesaurusPanel);

        var thesaurusTab = new TabItem { Header = "韦氏同义" };
        thesaurusTab.Content = new ScrollViewer
        {
            Content = thesaurusContent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        tabs.Items.Add(thesaurusTab);

        var openDictionaryContent = new StackPanel { Margin = new Thickness(12) };
        openDictionaryContent.Children.Add(new TextBlock
        {
            Text = "Open Dictionary · Wiktionary",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 8)
        });

        _openDictionaryStatus = new TextBlock
        {
            Text = "Looking up…",
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 10)
        };
        openDictionaryContent.Children.Add(_openDictionaryStatus);
        _openDictionaryPanel = new StackPanel();
        openDictionaryContent.Children.Add(_openDictionaryPanel);

        var openDictionaryTab = new TabItem { Header = "开放词典" };
        openDictionaryTab.Content = new ScrollViewer
        {
            Content = openDictionaryContent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        tabs.Items.Add(openDictionaryTab);

        // Direct, user-initiated browsing of the official Merriam-Webster page.
        // The page is rendered by WebView2; WinLens does not scrape or cache its content.
        var websiteLayout = new DockPanel { LastChildFill = true, Margin = new Thickness(6) };
        var websiteToolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };

        var back = MakeButton("←", 38);
        back.ToolTip = "Back";
        back.Click += (_, _) =>
        {
            if (_merriamWebView.CoreWebView2?.CanGoBack == true)
                _merriamWebView.CoreWebView2.GoBack();
        };
        websiteToolbar.Children.Add(back);

        var forward = MakeButton("→", 38);
        forward.ToolTip = "Forward";
        forward.Click += (_, _) =>
        {
            if (_merriamWebView.CoreWebView2?.CanGoForward == true)
                _merriamWebView.CoreWebView2.GoForward();
        };
        websiteToolbar.Children.Add(forward);

        var reload = MakeButton("刷新", 48);
        reload.Click += async (_, _) =>
        {
            if (_merriamWebViewReady)
                _merriamWebView.CoreWebView2?.Reload();
            else
                await EnsureMerriamWebViewAsync();
        };
        websiteToolbar.Children.Add(reload);

        websiteToolbar.Children.Add(_webAddressBox);

        var go = MakeButton("转到", 48);
        go.Click += (_, _) => NavigateMerriamAddressBox();
        websiteToolbar.Children.Add(go);

        _webAddressBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                NavigateMerriamAddressBox();
            }
        };

        var openExternal = MakeButton("外部打开", 72);
        openExternal.Click += (_, _) => OpenUrl(
            _merriamWebView.CoreWebView2?.Source ?? BuildMerriamWebsterUrl());
        websiteToolbar.Children.Add(openExternal);

        var installRuntime = MakeButton("安装 WebView2 Runtime", 142);
        installRuntime.ToolTip = "打开微软官方 WebView2 Runtime 下载页面";
        installRuntime.Click += (_, _) => OpenUrl(
            "https://developer.microsoft.com/microsoft-edge/webview2/");
        websiteToolbar.Children.Add(installRuntime);

        DockPanel.SetDock(websiteToolbar, Dock.Top);
        websiteLayout.Children.Add(websiteToolbar);

        DockPanel.SetDock(_webStatus, Dock.Bottom);
        websiteLayout.Children.Add(_webStatus);
        websiteLayout.Children.Add(_merriamWebView);

        var merriamWebsiteTab = new TabItem
        {
            Header = "韦氏官网",
            Content = websiteLayout
        };
        tabs.Items.Add(merriamWebsiteTab);
        tabs.SelectionChanged += async (_, e) =>
        {
            if (e.AddedItems.Contains(merriamWebsiteTab))
                await EnsureMerriamWebViewAsync();
        };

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
        Closed += (_, _) =>
        {
            try { _merriamWebView.Dispose(); }
            catch { /* WebView2 may never have been initialized. */ }
        };
    }

    private string BuildMerriamWebsterUrl() =>
        "https://www.merriam-webster.com/dictionary/" + Uri.EscapeDataString(_term);

    private async Task EnsureMerriamWebViewAsync()
    {
        if (_merriamWebViewReady || _merriamWebViewInitializing)
            return;

        _merriamWebViewInitializing = true;
        _webStatus.ToolTip = null;
        _webStatus.Text = "正在检查 Microsoft Edge WebView2 Runtime…";
        string? runtimeVersion = null;

        try
        {
            // Check the installed Evergreen Runtime explicitly. Do not label every
            // initialization failure as a missing Runtime: profile, permissions,
            // loader, and environment errors can all fail after Runtime is installed.
            try
            {
                runtimeVersion = CoreWebView2Environment.GetAvailableBrowserVersionString();
            }
            catch (WebView2RuntimeNotFoundException ex)
            {
                _webStatus.Text =
                    "未检测到 Microsoft Edge WebView2 Runtime。请安装 Evergreen Runtime 后重试。详细信息：" +
                    ex.Message;
                _webStatus.ToolTip = ex.ToString();
                return;
            }

            _webStatus.Text = "已检测到 WebView2 Runtime " + runtimeVersion + "，正在初始化内置浏览器…";

            string userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinLens",
                "WebView2");
            Directory.CreateDirectory(userDataFolder);

            var environment = await CoreWebView2Environment.CreateAsync(
                userDataFolder: userDataFolder);
            await _merriamWebView.EnsureCoreWebView2Async(environment);

            var core = _merriamWebView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.NewWindowRequested += (_, e) =>
            {
                // Keep ordinary site navigation in this official-site tab.
                e.Handled = true;
                core.Navigate(e.Uri);
            };
            core.SourceChanged += (_, _) =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _webAddressBox.Text = core.Source;
                }));
            };

            _merriamWebView.NavigationStarting += (_, _) =>
                _webStatus.Text = "正在加载韦氏官网…";
            _merriamWebView.NavigationCompleted += (_, e) =>
            {
                _webStatus.Text = e.IsSuccess
                    ? "韦氏官网 · " + (core.DocumentTitle ?? core.Source)
                    : "网页加载失败：" + e.WebErrorStatus +
                      "。可检查网络，或点击“外部打开”使用系统浏览器。";
            };

            core.Navigate(BuildMerriamWebsterUrl());
            _webStatus.ToolTip = "WebView2 Runtime " + runtimeVersion;
            _merriamWebViewReady = true;
        }
        catch (Exception ex)
        {
            string runtimeStatus = runtimeVersion is null
                ? "未能确认 WebView2 Runtime 状态"
                : "已检测到 WebView2 Runtime " + runtimeVersion;

            _webStatus.Text =
                runtimeStatus + "，但内置浏览器初始化失败（错误码 0x" +
                ex.HResult.ToString("X8") + "）：" + ex.Message +
                "。将鼠标悬停在此处查看详细错误。";
            _webStatus.ToolTip = ex.ToString();
        }
        finally
        {
            _merriamWebViewInitializing = false;
        }
    }

    private void NavigateMerriamAddressBox()
    {
        if (_merriamWebView.CoreWebView2 is null)
            return;

        string address = _webAddressBox.Text.Trim();
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            _webStatus.Text = "请输入以 http:// 或 https:// 开头的有效网址。";
            return;
        }

        _merriamWebView.CoreWebView2.Navigate(uri.AbsoluteUri);
    }

    public async Task LoadEntryAsync()
    {
        // Independent providers run in parallel so a slow response from one source
        // does not keep the other dictionary tabs empty.
        await Task.WhenAll(
            LoadDictionaryAsync(),
            LoadThesaurusAsync(),
            LoadOpenDictionaryAsync());
    }

    private async Task LoadDictionaryAsync()
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            _status.Text = "Add your Collegiate Dictionary API key in WinLens Settings to show definitions.";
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
            _status.Text = "Looking up… (up to 30 seconds per attempt)";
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

    private async Task LoadThesaurusAsync()
    {
        if (string.IsNullOrWhiteSpace(_thesaurusKey))
        {
            _thesaurusStatus.Text = "Add your Collegiate Thesaurus API key in WinLens Settings to show synonyms, related words and antonyms.";
            _thesaurusPanel.Children.Clear();
            var register = MakeButton("Register for the Collegiate Thesaurus API", 280);
            register.Height = 34;
            register.HorizontalAlignment = HorizontalAlignment.Left;
            register.Click += (_, _) => OpenUrl("https://www.dictionaryapi.com/register/index");
            _thesaurusPanel.Children.Add(register);
            return;
        }

        try
        {
            _thesaurusStatus.Text = "Looking up synonyms and antonyms… (up to 30 seconds per attempt)";
            var provider = new MerriamWebsterThesaurusProvider();
            var result = await provider.LookupAsync(_term, _thesaurusKey);
            RenderThesaurusResult(result);
        }
        catch (Exception ex)
        {
            _thesaurusStatus.Text = ex.Message;
            _thesaurusPanel.Children.Clear();
            var openOnline = MakeButton("Open Merriam-Webster Thesaurus", 240);
            openOnline.Height = 34;
            openOnline.HorizontalAlignment = HorizontalAlignment.Left;
            openOnline.Click += (_, _) => OpenUrl(
                "https://www.merriam-webster.com/thesaurus/" + Uri.EscapeDataString(_term));
            _thesaurusPanel.Children.Add(openOnline);
        }
    }

    private async Task LoadOpenDictionaryAsync()
    {
        try
        {
            _openDictionaryStatus.Text = "正在查询 Open Dictionary…";
            var result = await _openDictionaryProvider.LookupAsync(_term);
            if (result is null)
            {
                _openDictionaryStatus.Text = "没有找到完全匹配的词条。";
                _openDictionaryPanel.Children.Clear();
                var online = MakeButton("在 Wiktionary 中查看", 190);
                online.Height = 32;
                online.HorizontalAlignment = HorizontalAlignment.Left;
                online.Click += (_, _) => OpenUrl(
                    "https://en.wiktionary.org/wiki/" +
                    Uri.EscapeDataString(_term.Replace(' ', '_')));
                _openDictionaryPanel.Children.Add(online);
                return;
            }

            RenderOpenDictionaryResult(result);
        }
        catch (Exception ex)
        {
            _openDictionaryStatus.Text = ex.Message;
            _openDictionaryPanel.Children.Clear();
            var online = MakeButton("在 Wiktionary 中查看", 190);
            online.Height = 32;
            online.HorizontalAlignment = HorizontalAlignment.Left;
            online.Click += (_, _) => OpenUrl(
                "https://en.wiktionary.org/wiki/" +
                Uri.EscapeDataString(_term.Replace(' ', '_')));
            _openDictionaryPanel.Children.Add(online);
        }
    }

    private void RenderOpenDictionaryResult(OpenDictionaryLookupResult result)
    {
        _openDictionaryPanel.Children.Clear();

        int definitionCount = result.Payload.Entries
            .SelectMany(entry => entry.PartsOfSpeech)
            .SelectMany(part => part.Senses)
            .Count(sense => !string.IsNullOrWhiteSpace(sense.Definition));

        if (definitionCount == 0)
        {
            _openDictionaryStatus.Text =
                "Open Dictionary returned source information but no definitions. Please try again or open the source entry.";
            var sourceLink = MakeButton("Open Wiktionary entry", 190);
            sourceLink.Height = 32;
            sourceLink.HorizontalAlignment = HorizontalAlignment.Left;
            sourceLink.Click += (_, _) => OpenUrl(
                "https://en.wiktionary.org/wiki/" +
                Uri.EscapeDataString(_term.Replace(' ', '_')));
            _openDictionaryPanel.Children.Add(sourceLink);
            return;
        }


        var payload = result.Payload;
        string cacheStatus = result.IsStale
            ? "本地缓存（离线旧数据）"
            : result.FromCache ? "本地缓存" : "在线查询";
        string apiSource = payload.ApiVersion == "v2 compatibility fallback"
            ? " · v2 兼容回退"
            : " · v3 完整词条";
        _openDictionaryStatus.Text =
            $"找到 {definitionCount} 条释义 · {cacheStatus}{apiSource}" +
            (result.IsStale ? $" · 缓存日期 {result.FetchedAtUtc.ToLocalTime():yyyy-MM-dd}" : "");

        foreach (var entry in payload.Entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.Etymology))
                AddSimpleSection(_openDictionaryPanel, "Etymology", entry.Etymology);

            if (entry.Pronunciations.Count > 0)
            {
                var pronunciations = entry.Pronunciations
                    .Select(p =>
                    {
                        string ipa = p.Ipa ?? p.Enpr ?? "";
                        string accent = p.Accents.Count > 0
                            ? " [" + string.Join(", ", p.Accents) + "]"
                            : "";
                        string tags = p.Tags.Count > 0
                            ? " · " + string.Join(", ", p.Tags)
                            : "";
                        return string.IsNullOrWhiteSpace(ipa) ? null : ipa + accent + tags;
                    })
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (pronunciations.Length > 0)
                    AddSimpleSection(_openDictionaryPanel, "Pronunciation (IPA)", string.Join("   ", pronunciations));
            }

            if (entry.Audio.Count > 0)
            {
                AddSectionHeading(_openDictionaryPanel, "Audio");
                foreach (var audio in entry.Audio)
                {
                    string? audioUrl = audio.Mp3Url ?? audio.OggUrl;
                    if (!Uri.TryCreate(audioUrl, UriKind.Absolute, out var audioUri) ||
                        (audioUri.Scheme != Uri.UriSchemeHttps && audioUri.Scheme != Uri.UriSchemeHttp))
                        continue;

                    string accent = audio.Accents.Count > 0
                        ? string.Join(", ", audio.Accents)
                        : audio.Tags.Count > 0 ? string.Join(", ", audio.Tags) : "Audio";
                    var play = MakeButton("Open audio · " + accent, 160);
                    play.HorizontalAlignment = HorizontalAlignment.Left;
                    play.Margin = new Thickness(0, 2, 0, 3);
                    play.Click += (_, _) => OpenUrl(audioUri.AbsoluteUri);
                    _openDictionaryPanel.Children.Add(play);

                    var attribution = string.Join(" · ", new[]
                    {
                        string.IsNullOrWhiteSpace(audio.Author) ? null : "Author: " + audio.Author,
                        string.IsNullOrWhiteSpace(audio.License?.Name) ? null : "License: " + audio.License!.Name
                    }.Where(value => value is not null));
                    if (!string.IsNullOrWhiteSpace(attribution))
                        _openDictionaryPanel.Children.Add(MutedText(attribution, 10));

                    if (Uri.TryCreate(audio.SourceUrl, UriKind.Absolute, out var sourceUri) &&
                        (sourceUri.Scheme == Uri.UriSchemeHttps || sourceUri.Scheme == Uri.UriSchemeHttp))
                    {
                        var sourceButton = MakeButton("Audio source", 100);
                        sourceButton.HorizontalAlignment = HorizontalAlignment.Left;
                        sourceButton.Margin = new Thickness(0, 0, 0, 4);
                        sourceButton.Click += (_, _) => OpenUrl(sourceUri.AbsoluteUri);
                        _openDictionaryPanel.Children.Add(sourceButton);
                    }

                    if (Uri.TryCreate(audio.License?.Url, UriKind.Absolute, out var licenseUri) &&
                        (licenseUri.Scheme == Uri.UriSchemeHttps || licenseUri.Scheme == Uri.UriSchemeHttp))
                    {
                        var licenseButton = MakeButton("Audio license", 100);
                        licenseButton.HorizontalAlignment = HorizontalAlignment.Left;
                        licenseButton.Margin = new Thickness(0, 0, 0, 4);
                        licenseButton.Click += (_, _) => OpenUrl(licenseUri.AbsoluteUri);
                        _openDictionaryPanel.Children.Add(licenseButton);
                    }
                }
            }

            foreach (var part in entry.PartsOfSpeech)
            {
                AddSectionHeading(
                    _openDictionaryPanel,
                    string.IsNullOrWhiteSpace(part.PartOfSpeech) ? "Definition" : part.PartOfSpeech);

                if (part.Forms.Count > 0)
                {
                    string forms = string.Join(", ", part.Forms
                        .Where(form => !string.IsNullOrWhiteSpace(form.Form))
                        .Select(form => form.Form +
                            (form.Tags.Count > 0 ? " (" + string.Join(", ", form.Tags) + ")" : "")));
                    if (!string.IsNullOrWhiteSpace(forms))
                        AddSimpleSection(_openDictionaryPanel, "Forms", forms);
                }

                foreach (var sense in part.Senses)
                {
                    if (sense.ParentDefinitions.Count > 0)
                        _openDictionaryPanel.Children.Add(MutedText(
                            "Context: " + string.Join(" / ", sense.ParentDefinitions), 10));

                    var labels = sense.Tags.Concat(sense.Topics)
                        .Concat(string.IsNullOrWhiteSpace(sense.Qualifier)
                            ? Array.Empty<string>()
                            : new[] { sense.Qualifier! })
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    AddLabelLine(_openDictionaryPanel, labels);

                    if (!string.IsNullOrWhiteSpace(sense.Definition))
                        _openDictionaryPanel.Children.Add(new TextBlock
                        {
                            Text = "• " + sense.Definition,
                            Foreground = MainText,
                            FontSize = 12,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 2, 0, 5)
                        });

                    foreach (var example in sense.Examples)
                    {
                        if (!string.IsNullOrWhiteSpace(example.Text))
                            _openDictionaryPanel.Children.Add(ExampleText(example.Text));
                        if (!string.IsNullOrWhiteSpace(example.Translation))
                            _openDictionaryPanel.Children.Add(MutedText("Translation: " + example.Translation, 10));
                        if (!string.IsNullOrWhiteSpace(example.Reference))
                            _openDictionaryPanel.Children.Add(MutedText("Reference: " + example.Reference, 10));
                    }

                    AddOpenDictionaryRelations(_openDictionaryPanel, "Synonyms", sense.Relations?.Synonyms);
                    AddOpenDictionaryRelations(_openDictionaryPanel, "Antonyms", sense.Relations?.Antonyms);
                    AddOpenDictionaryRelations(_openDictionaryPanel, "Related words", sense.Relations?.Related);
                    AddOpenDictionaryRelations(_openDictionaryPanel, "Derived words", sense.Relations?.Derived);
                }

                AddOpenDictionaryRelations(_openDictionaryPanel, "Synonyms", part.Relations?.Synonyms);
                AddOpenDictionaryRelations(_openDictionaryPanel, "Antonyms", part.Relations?.Antonyms);
            }
        }

        if (payload.SourceUrls.Count > 0 || payload.License is not null)
        {
            AddSectionHeading(_openDictionaryPanel, "Source & attribution");
            _openDictionaryPanel.Children.Add(MutedText(
                "Dictionary data from Wiktionary, extracted by Wiktextract and published by kaikki.org.",
                10));
            _openDictionaryPanel.Children.Add(MutedText(
                "Content license: " + (payload.License?.Name ?? "CC BY-SA 4.0"), 10));

            if (Uri.TryCreate(payload.License?.Url ??
                    "https://creativecommons.org/licenses/by-sa/4.0/",
                    UriKind.Absolute, out var licenseUrl))
            {
                var licenseButton = MakeButton("View content license", 150);
                licenseButton.HorizontalAlignment = HorizontalAlignment.Left;
                licenseButton.Margin = new Thickness(0, 3, 0, 4);
                licenseButton.Click += (_, _) => OpenUrl(licenseUrl.AbsoluteUri);
                _openDictionaryPanel.Children.Add(licenseButton);
            }

            foreach (var source in payload.SourceUrls.Take(6))
            {
                if (!Uri.TryCreate(source, UriKind.Absolute, out var sourceUri) ||
                    (sourceUri.Scheme != Uri.UriSchemeHttps && sourceUri.Scheme != Uri.UriSchemeHttp))
                    continue;
                var sourceButton = MakeButton("Wiktionary source", 130);
                sourceButton.HorizontalAlignment = HorizontalAlignment.Left;
                sourceButton.Margin = new Thickness(0, 2, 0, 2);
                sourceButton.Click += (_, _) => OpenUrl(sourceUri.AbsoluteUri);
                _openDictionaryPanel.Children.Add(sourceButton);
            }
        }
    }

    private static void AddOpenDictionaryRelations(
        StackPanel body,
        string heading,
        System.Collections.Generic.IReadOnlyList<OpenDictionaryRelatedWord>? words)
    {
        if (words is null)
            return;

        var values = words
            .Select(item => item.Word)
            .Where(word => !string.IsNullOrWhiteSpace(word))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(30)
            .ToArray();

        if (values.Length > 0)
            AddSimpleSection(body, heading, string.Join(", ", values!));
    }

    private void RenderThesaurusResult(ThesaurusLookupResponse result)
    {
        _thesaurusPanel.Children.Clear();

        if (result.Entries.Count == 0)
        {
            _thesaurusStatus.Text = result.Suggestions.Count > 0
                ? "No exact thesaurus entry was found. Did you mean:"
                : "No thesaurus entry was found for this selection.";

            foreach (var suggestion in result.Suggestions.Take(12))
            {
                var button = MakeButton(suggestion, Math.Min(260, Math.Max(90, suggestion.Length * 9)));
                button.HorizontalAlignment = HorizontalAlignment.Left;
                button.Margin = new Thickness(0, 3, 0, 3);
                button.Click += async (_, _) =>
                {
                    _thesaurusStatus.Text = $"Looking up {suggestion}…";
                    _thesaurusPanel.Children.Clear();
                    try
                    {
                        var provider = new MerriamWebsterThesaurusProvider();
                        RenderThesaurusResult(
                            await provider.LookupAsync(suggestion, _thesaurusKey!));
                    }
                    catch (Exception ex)
                    {
                        _thesaurusStatus.Text = ex.Message;
                    }
                };
                _thesaurusPanel.Children.Add(button);
            }
            return;
        }

        _thesaurusStatus.Text = $"Found {result.Entries.Count} thesaurus entr{(result.Entries.Count == 1 ? "y" : "ies")}. Groups are kept separate by sense.";
        foreach (var entry in result.Entries)
            _thesaurusPanel.Children.Add(RenderThesaurusEntry(entry));

        _thesaurusStatus.Text += "  Source: Merriam-Webster's Collegiate® Thesaurus.";
    }

    private UIElement RenderThesaurusEntry(ThesaurusEntry entry)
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
        var heading = new WrapPanel();
        heading.Children.Add(new TextBlock
        {
            Text = "Synonyms of " + entry.Headword,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 8, 0)
        });
        if (!string.IsNullOrWhiteSpace(entry.PartOfSpeech))
            heading.Children.Add(MutedText(entry.PartOfSpeech, 12));
        body.Children.Add(heading);

        foreach (var sense in entry.Senses)
            RenderThesaurusSense(body, sense, 0);

        bool hasSenseSynonyms = HasSenseWordGroups(entry.Senses, synonyms: true);
        bool hasSenseAntonyms = HasSenseWordGroups(entry.Senses, synonyms: false);
        if (!hasSenseSynonyms)
            AddWordGroups(body, entry.AllSynonyms, "Synonyms (entry index)");
        if (!hasSenseAntonyms)
            AddWordGroups(body, entry.AllAntonyms, "Antonyms (entry index)");

        var online = MakeButton("Open full online thesaurus entry", 250);
        online.Height = 30;
        online.HorizontalAlignment = HorizontalAlignment.Left;
        online.Margin = new Thickness(0, 12, 0, 0);
        online.Click += (_, _) => OpenUrl(
            "https://www.merriam-webster.com/thesaurus/" + Uri.EscapeDataString(entry.Headword));
        body.Children.Add(online);

        card.Child = body;
        return card;
    }

    private static void RenderThesaurusSense(StackPanel body, ThesaurusSense sense, int depth)
    {
        var senseHeading = new WrapPanel { Margin = new Thickness(0, 10, 0, 3) };
        if (!string.IsNullOrWhiteSpace(sense.Number))
            senseHeading.Children.Add(MutedText(sense.Number + ". ", 12));
        if (!string.IsNullOrWhiteSpace(sense.Divider))
            senseHeading.Children.Add(new TextBlock
            {
                Text = "as in " + sense.Divider,
                FontWeight = FontWeights.SemiBold,
                Foreground = Accent,
                TextWrapping = TextWrapping.Wrap
            });
        if (senseHeading.Children.Count > 0)
            body.Children.Add(senseHeading);

        if (!string.IsNullOrWhiteSpace(sense.Definition))
            body.Children.Add(new TextBlock
            {
                Text = sense.Definition,
                Foreground = MainText,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4)
            });

        AddThesaurusGroups(body, "Synonyms & Similar Words", sense.Synonyms);
        AddThesaurusGroups(body, "Synonyms & Near Synonyms", sense.SimilarWords);
        AddThesaurusGroups(body, "Related Words", sense.RelatedWords);
        AddThesaurusGroups(body, "Synonymous Phrases", sense.Phrases);
        AddThesaurusGroups(body, "Near Antonyms", sense.NearAntonyms);
        AddThesaurusGroups(body, "Antonyms", sense.Antonyms);
        AddThesaurusGroups(body, "Antonyms & Near Antonyms", sense.Opposites);

        AddThesaurusReferences(body, "Synonym cross-references", sense.SynonymCrossReferences);

        foreach (var subSense in sense.SubSenses)
        {
            var nested = new StackPanel { Margin = new Thickness(18, 0, 0, 0) };
            RenderThesaurusSense(nested, subSense, depth + 1);
            body.Children.Add(nested);
        }
    }

    private static bool HasSenseWordGroups(
        System.Collections.Generic.IReadOnlyList<ThesaurusSense> senses,
        bool synonyms)
    {
        return senses.Any(sense =>
            (synonyms
                ? sense.Synonyms.Count > 0 || sense.SimilarWords.Count > 0
                : sense.NearAntonyms.Count > 0 || sense.Antonyms.Count > 0 || sense.Opposites.Count > 0)
            || HasSenseWordGroups(sense.SubSenses, synonyms));
    }

    private static void AddThesaurusGroups(
        StackPanel body,
        string heading,
        System.Collections.Generic.IReadOnlyList<ThesaurusWordGroup> groups)
    {
        if (groups.Count == 0)
            return;

        AddSectionHeading(body, heading);
        foreach (var group in groups)
        {
            var wrap = new WrapPanel { Margin = new Thickness(0, 1, 0, 4) };
            foreach (var word in group.Words)
            {
                var label = word.Word;
                if (word.Labels.Count > 0)
                    label += " (" + string.Join(", ", word.Labels) + ")";
                if (word.Variants.Count > 0)
                    label += " [" + string.Join("; ", word.Variants) + "]";
                var wordText = MutedText(label, 12);
                wordText.Margin = new Thickness(0, 0, 12, 4);
                wrap.Children.Add(wordText);
            }
            body.Children.Add(wrap);
        }
    }

    private static void AddThesaurusReferences(
        StackPanel body,
        string heading,
        System.Collections.Generic.IReadOnlyList<string> references)
    {
        if (references.Count == 0)
            return;

        AddSectionHeading(body, heading);
        var wrap = new WrapPanel();
        foreach (var reference in references)
        {
            var term = reference.Split(':')[0];
            var link = MakeButton(reference, Math.Min(220, Math.Max(80, reference.Length * 8)));
            link.Height = 25;
            link.Margin = new Thickness(2, 0, 4, 3);
            link.Click += (_, _) => OpenUrl(
                "https://www.merriam-webster.com/thesaurus/" + Uri.EscapeDataString(term));
            wrap.Children.Add(link);
        }
        body.Children.Add(wrap);
    }

    private static void AddWordGroups(StackPanel body, System.Collections.Generic.IReadOnlyList<string> words, string heading)
    {
        if (words.Count == 0)
            return;
        AddSectionHeading(body, heading);
        body.Children.Add(new TextBlock
        {
            Text = string.Join(", ", words),
            Foreground = MainText,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });
    }

    public void ShowNearSelection()
    {
        Show();
        Activate();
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

            foreach (var suggestion in result.Suggestions.Take(10))
            {
                var button = MakeButton(suggestion, Math.Min(260, Math.Max(90, suggestion.Length * 9)));
                button.HorizontalAlignment = HorizontalAlignment.Left;
                button.Margin = new Thickness(0, 3, 0, 3);
                button.Click += async (_, _) =>
                {
                    _resultPanel.Children.Clear();
                    try
                    {
                        _status.Text = $"Looking up {suggestion}…";
                        var replacement = new MerriamWebsterDictionaryProvider();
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

        _status.Text = $"Found {result.Entries.Count} Merriam-Webster entr{(result.Entries.Count == 1 ? "y" : "ies")}.";
        foreach (var entry in result.Entries)
            _resultPanel.Children.Add(RenderEntry(entry));

        _resultPanel.Children.Add(RenderWebsiteOnlySections());

        _status.Text += "  Source: Merriam-Webster's Collegiate® Dictionary.";
    }

    private UIElement RenderWebsiteOnlySections()
    {
        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(38, 44, 56)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(68, 78, 94)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, 10)
        };

        var body = new StackPanel();
        AddSectionHeading(body, "More sections on Merriam-Webster.com");
        body.Children.Add(new TextBlock
        {
            Text = "The Collegiate APIs do not provide the website's Browse Nearby Words, Rhymes, Phrases Containing, Recent Examples on the Web, or Did you know? modules. They are editorial or site-navigation content outside the two API responses. The dictionary and thesaurus data available through your API keys are shown above and in the Thesaurus tab.",
            Foreground = Muted,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap
        });

        var open = MakeButton("Open full Merriam-Webster webpage", 250);
        open.Height = 30;
        open.HorizontalAlignment = HorizontalAlignment.Left;
        open.Margin = new Thickness(0, 9, 0, 0);
        open.Click += (_, _) => OpenUrl(
            "https://www.merriam-webster.com/dictionary/" + Uri.EscapeDataString(_term));
        body.Children.Add(open);

        card.Child = body;
        return card;
    }

    private UIElement RenderEntry(DictionaryEntry entry)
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
        if (entry.Homograph is int homograph)
            heading.Children.Add(MutedText(homograph.ToString(), 11));
        if (!string.IsNullOrWhiteSpace(entry.PartOfSpeech))
            heading.Children.Add(MutedText(entry.PartOfSpeech, 12));
        var sectionLabel = entry.Section switch
        {
            "geog" => "Geographical entry",
            "biog" => "Biographical entry",
            "idioms" => "Idioms and phrases",
            "fw&p" => "Foreign words and phrases",
            _ => ""
        };
        if (!string.IsNullOrWhiteSpace(sectionLabel))
            heading.Children.Add(MutedText(" · " + sectionLabel, 11));
        body.Children.Add(heading);

        AddLabelLine(body, entry.Labels);

        if (entry.Pronunciations.Count > 0)
        {
            var pronunciationRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 8) };
            foreach (var pronunciation in entry.Pronunciations)
            {
                var label = string.IsNullOrWhiteSpace(pronunciation.Respelling)
                    ? pronunciation.Label ?? ""
                    : "/" + pronunciation.Respelling + "/";
                if (!string.IsNullOrWhiteSpace(label))
                    pronunciationRow.Children.Add(MutedText(label, 12));

                if (!string.IsNullOrWhiteSpace(pronunciation.AudioUrl))
                {
                    var audio = MakeButton("Play audio", 78);
                    audio.Height = 25;
                    audio.Margin = new Thickness(6, 0, 10, 0);
                    audio.Click += (_, _) => OpenUrl(pronunciation.AudioUrl!);
                    pronunciationRow.Children.Add(audio);
                }
            }
            body.Children.Add(pronunciationRow);
        }

        AddWordForms(body, "Variants", entry.Variants);
        AddWordForms(body, "Inflections", entry.Inflections);
        AddWordForms(body, "Related forms", entry.RelatedForms);

        // Merriam-Webster explicitly documents shortdef as an alternate short
        // preview, not content to show alongside the full sense tree.
        if (entry.Senses.Count == 0 && entry.QuickDefinitions.Count > 0)
        {
            AddSectionHeading(body, "Quick definitions");
            for (int i = 0; i < entry.QuickDefinitions.Count; i++)
            {
                body.Children.Add(new TextBlock
                {
                    Text = $"{i + 1}. {entry.QuickDefinitions[i]}",
                    Foreground = MainText,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 1, 0, 3)
                });
            }
        }

        if (entry.Senses.Count > 0)
        {
            AddSectionHeading(body, "Definitions");
            foreach (var sense in entry.Senses)
                RenderSense(body, sense, 0);
        }

        if (entry.Phrases.Count > 0)
        {
            AddSectionHeading(body, "Phrases and phrasal expressions");
            body.Children.Add(MutedText(
                "These are run-on phrases supplied with this dictionary entry; they are not the website's separate “Phrases Containing” index.",
                10));
            foreach (var phrase in entry.Phrases)
            {
                var phraseHeading = new WrapPanel { Margin = new Thickness(0, 5, 0, 2) };
                phraseHeading.Children.Add(new TextBlock
                {
                    Text = "— " + phrase.Phrase,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    TextWrapping = TextWrapping.Wrap
                });
                if (!string.IsNullOrWhiteSpace(phrase.PartOfSpeech))
                    phraseHeading.Children.Add(MutedText("  " + phrase.PartOfSpeech, 11));
                body.Children.Add(phraseHeading);

                foreach (var sense in phrase.Senses)
                    RenderSense(body, sense, 1);
            }
        }

        if (entry.SupplementalExamples.Count > 0)
        {
            AddSectionHeading(body, "Additional examples");
            foreach (var example in entry.SupplementalExamples)
                body.Children.Add(ExampleText(example));
        }

        if (entry.Quotes.Count > 0)
        {
            AddSectionHeading(body, "Examples of " + entry.Headword + " in a Sentence");
            foreach (var quote in entry.Quotes)
            {
                body.Children.Add(ExampleText(quote.Text));
                var attribution = string.Join(", ", new[]
                {
                    quote.Author,
                    quote.Source,
                    quote.Date
                }.Where(value => !string.IsNullOrWhiteSpace(value)));
                if (!string.IsNullOrWhiteSpace(attribution))
                    body.Children.Add(MutedText("— " + attribution, 10));
            }
        }

        RenderParagraphs(body, "Usage notes", entry.UsageNotes);
        RenderParagraphs(body, "Synonym discussions", entry.SynonymNotes);

        if (!string.IsNullOrWhiteSpace(entry.Etymology))
            AddSimpleSection(body, "Word History / Word Origin", entry.Etymology);

        if (!string.IsNullOrWhiteSpace(entry.FirstKnownUse))
            AddSimpleSection(body, "First known use", entry.FirstKnownUse);

        if (entry.Artwork is not null)
        {
            var caption = string.IsNullOrWhiteSpace(entry.Artwork.Caption)
                ? "View illustration"
                : entry.Artwork.Caption;
            AddSectionHeading(body, "Illustration");
            var artLink = MakeButton("Open illustration", 150);
            artLink.Height = 28;
            artLink.HorizontalAlignment = HorizontalAlignment.Left;
            artLink.Click += (_, _) => OpenUrl(
                "https://www.merriam-webster.com/art/dict/" +
                Uri.EscapeDataString(entry.Artwork.Id) + ".htm");
            body.Children.Add(artLink);
            body.Children.Add(new TextBlock
            {
                Text = caption,
                Foreground = Muted,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            });
        }

        foreach (var table in entry.Tables)
        {
            var tableLink = MakeButton(table.DisplayName, Math.Min(260, Math.Max(130, table.DisplayName.Length * 8)));
            tableLink.Height = 28;
            tableLink.HorizontalAlignment = HorizontalAlignment.Left;
            tableLink.Margin = new Thickness(0, 4, 0, 0);
            tableLink.Click += (_, _) => OpenUrl(
                "https://www.merriam-webster.com/table/collegiate/" +
                Uri.EscapeDataString(table.Id) + ".htm");
            body.Children.Add(tableLink);
        }

        if (entry.CognateCrossReferences.Count > 0)
        {
            AddSectionHeading(body, "Related spellings and cognates");
            foreach (var reference in entry.CognateCrossReferences)
            {
                var label = string.IsNullOrWhiteSpace(reference.Label)
                    ? reference.Word
                    : reference.Label + " " + reference.Word;
                if (!string.IsNullOrWhiteSpace(reference.SenseNumber))
                    label += " (sense " + reference.SenseNumber + ")";

                var link = MakeButton(label, Math.Min(300, Math.Max(130, label.Length * 7)));
                link.Height = 28;
                link.HorizontalAlignment = HorizontalAlignment.Left;
                link.Margin = new Thickness(0, 3, 0, 0);
                link.Click += (_, _) => OpenUrl(
                    "https://www.merriam-webster.com/dictionary/" +
                    Uri.EscapeDataString(reference.TargetId));
                body.Children.Add(link);
            }
        }

        if (entry.CrossReferences.Count > 0)
            AddSimpleSection(body, "See also", string.Join("; ", entry.CrossReferences));

        if (entry.Stems.Count > 0)
        {
            var visibleStems = entry.Stems.Take(18).ToArray();
            AddSimpleSection(body, "Search forms", string.Join(", ", visibleStems) +
                (entry.Stems.Count > visibleStems.Length ? " …" : ""));
        }

        var onlineDictionary = MakeButton("Open full Merriam-Webster entry", 250);
        onlineDictionary.Height = 28;
        onlineDictionary.HorizontalAlignment = HorizontalAlignment.Left;
        onlineDictionary.Margin = new Thickness(0, 10, 0, 0);
        onlineDictionary.Click += (_, _) => OpenUrl(
            "https://www.merriam-webster.com/dictionary/" + Uri.EscapeDataString(entry.Headword));
        body.Children.Add(onlineDictionary);

        card.Child = body;
        return card;
    }

    private static void RenderSense(StackPanel body, DictionarySense sense, int depth)
    {
        var indent = new Thickness(10 + depth * 14, 2, 0, 3);
        var top = new WrapPanel { Margin = indent };

        if (!string.IsNullOrWhiteSpace(sense.Number))
            top.Children.Add(new TextBlock
            {
                Text = sense.Number + ".",
                FontWeight = FontWeights.SemiBold,
                Foreground = Accent,
                Margin = new Thickness(0, 0, 6, 0)
            });

        if (!string.IsNullOrWhiteSpace(sense.Divider))
            top.Children.Add(MutedText(sense.Divider, 11));

        if (sense.Labels.Count > 0)
            top.Children.Add(MutedText("  [" + string.Join(", ", sense.Labels) + "]", 10));

        if (top.Children.Count > 0)
            body.Children.Add(top);

        if (!string.IsNullOrWhiteSpace(sense.Definition))
            body.Children.Add(new TextBlock
            {
                Text = sense.Definition,
                Foreground = MainText,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(10 + depth * 14, 0, 0, 4)
            });

        foreach (var example in sense.Examples)
            body.Children.Add(ExampleText(example, 22 + depth * 14));

        foreach (var note in sense.UsageNotes)
            body.Children.Add(new TextBlock
            {
                Text = "Usage: " + note,
                Foreground = Muted,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(22 + depth * 14, 1, 0, 3)
            });

        if (!string.IsNullOrWhiteSpace(sense.Etymology))
            body.Children.Add(new TextBlock
            {
                Text = "Word origin: " + sense.Etymology,
                Foreground = Muted,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(22 + depth * 14, 1, 0, 3)
            });

        foreach (var subSense in sense.SubSenses)
            RenderSense(body, subSense, depth + 1);
    }

    private static void RenderParagraphs(
        StackPanel body,
        string sectionTitle,
        System.Collections.Generic.IReadOnlyList<DictionaryParagraph> paragraphs)
    {
        if (paragraphs.Count == 0)
            return;

        AddSectionHeading(body, sectionTitle);
        foreach (var paragraph in paragraphs)
        {
            if (!string.IsNullOrWhiteSpace(paragraph.Heading))
                body.Children.Add(new TextBlock
                {
                    Text = paragraph.Heading,
                    Foreground = Accent,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 5, 0, 3)
                });

            if (!string.IsNullOrWhiteSpace(paragraph.Text))
                body.Children.Add(new TextBlock
                {
                    Text = paragraph.Text,
                    Foreground = MainText,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 3)
                });

            foreach (var example in paragraph.Examples)
                body.Children.Add(ExampleText(example));

            if (paragraph.CrossReferences.Count > 0)
            {
                var refs = new WrapPanel { Margin = new Thickness(0, 4, 0, 2) };
                refs.Children.Add(MutedText("See also: ", 11));
                foreach (var reference in paragraph.CrossReferences)
                {
                    var link = MakeButton(reference, Math.Min(210, Math.Max(80, reference.Length * 8)));
                    link.Height = 25;
                    link.Margin = new Thickness(2, 0, 4, 2);
                    link.Click += (_, _) => OpenUrl(
                        "https://www.merriam-webster.com/dictionary/" +
                        Uri.EscapeDataString(reference));
                    refs.Children.Add(link);
                }
                body.Children.Add(refs);
            }
        }
    }

    private static void AddWordForms(
        StackPanel body,
        string heading,
        System.Collections.Generic.IReadOnlyList<DictionaryWordForm> forms)
    {
        if (forms.Count == 0)
            return;

        var row = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        row.Children.Add(MutedText(heading + ": ", 11));
        foreach (var form in forms)
        {
            var label = string.IsNullOrWhiteSpace(form.Label) ? "" : " (" + form.Label + ")";
            row.Children.Add(MutedText(form.Word + label + "   ", 11));
        }
        body.Children.Add(row);
    }

    private static void AddLabelLine(StackPanel body, System.Collections.Generic.IReadOnlyList<string> labels)
    {
        if (labels.Count == 0)
            return;

        body.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", labels),
            Foreground = Muted,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 4)
        });
    }

    private static void AddSectionHeading(StackPanel body, string heading)
    {
        body.Children.Add(new TextBlock
        {
            Text = heading,
            FontWeight = FontWeights.SemiBold,
            Foreground = Accent,
            FontSize = 12,
            Margin = new Thickness(0, 11, 0, 5)
        });
    }

    private static void AddSimpleSection(StackPanel body, string heading, string text)
    {
        AddSectionHeading(body, heading);
        body.Children.Add(new TextBlock
        {
            Text = text,
            Foreground = MainText,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });
    }

    private static TextBlock ExampleText(string example, double left = 14) => new()
    {
        Text = "“" + example + "”",
        FontSize = 11,
        FontStyle = FontStyles.Italic,
        Foreground = Muted,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(left, 1, 0, 4)
    };

    private static TextBlock MutedText(string text, double size) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = Muted,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap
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
