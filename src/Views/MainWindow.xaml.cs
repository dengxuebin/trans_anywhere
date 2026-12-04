using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using WinLens.Layout;
using WinLens.Models;
using WinLens.Native;
using WinLens.Services;
using WinLens.Services.SelectionCapture;
using WinLens.Services.Translation;
using DRectangle = System.Drawing.Rectangle;

namespace WinLens.Views;

public partial class MainWindow : Window, IDisposable
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    // Distinct ids: both hotkeys are registered against this window's HWND and WM_HOTKEY
    // is dispatched by id, so they must not collide.
    private const int FullScreenHotkeyId = 0xB001;
    private const int RegionHotkeyId     = 0xB002;
    // Esc while the spinner shows; registered only for that moment (see RunTranslateAsync).
    private const int CancelHotkeyId     = 0xB003;
    private const int SelectionHotkeyId  = 0xB004;
    private const int DictionaryHotkeyId = 0xB005;

    private readonly SettingsService _settings = new();
    private readonly OcrService _ocr = new();
    private readonly TranslationService _translator = new();
    private readonly UiAutomationSelectionCapture _selectionCapture = new(timeout: TimeSpan.FromMilliseconds(800));
    private readonly ClipboardSelectionCapture _clipboardSelectionCapture = new();
    private GlobalHotkey? _hotkey;
    private GlobalHotkey? _regionHotkey;
    private GlobalHotkey? _selectionHotkey;
    private GlobalHotkey? _dictionaryHotkey;
    private SelectionTranslationWindow? _selectionPopup;
    private DictionaryLookupWindow? _dictionaryPopup;
    private TextSelectionMonitor? _textSelectionMonitor;
    private LeftMouseReleaseMonitor? _leftMouseReleaseMonitor;
    private ControlKeyMonitor? _controlKeyMonitor;
    private SelectionCaptureResult? _lastObservedSelection;
    private DateTime _lastObservedSelectionUtc = DateTime.MinValue;
    private DateTime _lastControlTappedUtc = DateTime.MinValue;
    private bool _selectionCaptureInProgress;
    private bool _controlTapCapturePending;
    private SelectionActionWindow? _selectionActionPopup;
    private DispatcherTimer? _sumatraSelectionPollTimer;
    private bool _sumatraSelectionPollInProgress;
    private string? _sumatraPollCandidateKey;
    private int _sumatraPollStableCount;
    private string? _lastPublishedSumatraSelectionKey;
    private DateTime _lastSumatraPollDiagnosticUtc = DateTime.MinValue;
    private int _lastObservedForegroundProcessId = -1;
    private IntPtr _lastSumatraHitWindow;
    private Point _lastSumatraMousePoint;
    private bool _selectionHotkeyLive;
    private bool _dictionaryHotkeyLive;
    private string? _selectionHotkeyRegistrationError;
    private string? _dictionaryHotkeyRegistrationError;
    // Whether Windows accepted each shortcut; the tray menu only advertises live ones.
    private bool _hotkeyLive;
    private bool _regionHotkeyLive;
    private SettingsWindow? _settingsWindow;
    private OverlayWindow? _overlay;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private System.Windows.Forms.ContextMenuStrip? _trayContextMenu;
    private System.Drawing.Icon? _trayIconImage;
    private System.Windows.Forms.ToolStripMenuItem? _translateScreenTrayItem;
    private System.Windows.Forms.ToolStripMenuItem? _translateRegionTrayItem;
    private System.Windows.Forms.ToolStripMenuItem? _translateSelectionTrayItem;
    private System.Windows.Forms.ToolStripMenuItem? _lookupSelectionTrayItem;

    private bool _busy;
    // Set while a new capture closes the previous overlay (see RunTranslateAsync).
    private bool _replacingOverlay;
    private bool _settingsOwedBack;

    public MainWindow()
    {
        InitializeComponent();
        _settings.Load();
        WinLens.Theme.ThemeManager.SetPreference(_settings.Current.Theme);
        _translator.Configure(_settings.Current.ToEngineOptions());
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!SetTrayIcon())
        {
            Application.Current.Shutdown();
            return;
        }

        var (fullOk, regionOk) = RegisterHotkeys();

        // Offer one-click actions whenever an external application reports a native
        // text selection. Unsupported providers continue to work through the hotkeys.
        _textSelectionMonitor = new TextSelectionMonitor(_selectionCapture);
        _textSelectionMonitor.SelectionChanged += OnTextSelectionChanged;
        if (!_textSelectionMonitor.Start(out var selectionMonitorError))
        {
            ShowBalloonTip(
                "WinLens",
                "The floating selection menu could not start: " + selectionMonitorError +
                " You can still use Ctrl+Shift+Y and Ctrl+Shift+D.",
                System.Windows.Forms.ToolTipIcon.Warning);
        }

        // Observe a standalone Ctrl tap. Ctrl combinations remain untouched;
        // selection actions are captured after Ctrl is released.
        _controlKeyMonitor = new ControlKeyMonitor(Dispatcher);
        _controlKeyMonitor.ControlHeld += OnControlHeld;
        _controlKeyMonitor.ControlTapped += OnControlTapped;
        if (!_controlKeyMonitor.Start(out var controlMonitorError))
        {
            ShowBalloonTip(
                "WinLens",
                "The Ctrl selection trigger could not start: " + controlMonitorError +
                " You can still use Ctrl+Shift+Y and Ctrl+Shift+D.",
                System.Windows.Forms.ToolTipIcon.Warning);
        }

        // SumatraPDF exposes selection through a custom UIA Document fragment. Its
        // selection event is not consistently observed through desktop-root listeners,
        // so also sample the selection after mouse releases inside SumatraPDF.
        _leftMouseReleaseMonitor = new LeftMouseReleaseMonitor(Dispatcher);
        _leftMouseReleaseMonitor.LeftButtonReleased += OnGlobalLeftButtonReleased;
        bool mouseHookStarted = _leftMouseReleaseMonitor.Start(out var mouseMonitorError);
        if (!mouseHookStarted)
        {
            ShowBalloonTip(
                "WinLens",
                "PDF selection auto-actions are unavailable: " + mouseMonitorError +
                " You can still use Ctrl+Shift+Y and Ctrl+Shift+D.",
                System.Windows.Forms.ToolTipIcon.Warning);
        }

        // Poll while SumatraPDF is the foreground application. This is a fallback
        // for providers that raise UIA selection events unreliably and avoids relying
        // on the global mouse hook / point hit-test to discover a new selection.
        _sumatraSelectionPollTimer = new DispatcherTimer(
            DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _sumatraSelectionPollTimer.Tick += OnSumatraSelectionPollTick;
        _sumatraSelectionPollTimer.Start();
        SelectionCaptureDiagnostics.Write(
            $"startup: Sumatra selection poller started; mouseHookStarted={mouseHookStarted}; " +
            $"hookError={mouseMonitorError ?? "none"}");

        if (!fullOk || !regionOk)
        {
            // A balloon rather than the modal dialog this used to show: a shortcut another
            // app owns is worth telling the user about, but not worth blocking startup —
            // every action is still reachable from the tray menu.
            var dead = !fullOk && !regionOk ? "shortcuts are"
                     : !fullOk ? "translate shortcut is"
                     : "region shortcut is";
            ShowBalloonTip("WinLens",
                $"The {dead} already in use by another app. Change it in WinLens settings, "
                + "or use this tray menu.", System.Windows.Forms.ToolTipIcon.Warning);
        }

        if (!_selectionHotkeyLive)
            ShowBalloonTip("WinLens",
                "Ctrl+Shift+Y could not be registered: " + _selectionHotkeyRegistrationError +
                " Use the tray menu or close other WinLens instances.",
                System.Windows.Forms.ToolTipIcon.Warning);

        if (!_dictionaryHotkeyLive)
            ShowBalloonTip("WinLens",
                "Ctrl+Shift+D could not be registered: " + _dictionaryHotkeyRegistrationError +
                " Use the tray menu or close other WinLens instances.",
                System.Windows.Forms.ToolTipIcon.Warning);

        if (_settings.HotkeysWereReset)
            ShowBalloonTip("WinLens",
                "A saved shortcut wasn't valid and was reset to its default.", System.Windows.Forms.ToolTipIcon.Info);

        // If the app moved since "launch at startup" was enabled, the Run entry points
        // at a dead path; refresh it to the current executable.
        StartupRegistration.RefreshPathIfEnabled();

        // First run: show the window so the app isn't an invisible tray icon.
        if (!_settings.LoadedFromDisk)
            OpenSettings();
    }

    private bool SetTrayIcon()
    {
        try
        {
            var resource = Application.GetResourceStream(
                new Uri("pack://application:,,,/assets/winlens.ico"));
            if (resource is null)
                throw new InvalidOperationException("The embedded tray icon resource is missing.");

            using (var stream = resource.Stream)
                _trayIconImage = new System.Drawing.Icon(stream);

            _trayContextMenu = new System.Windows.Forms.ContextMenuStrip
            {
                ShowImageMargin = false,
                ShowCheckMargin = false,
                ShowItemToolTips = false,
                BackColor = System.Drawing.Color.FromArgb(28, 32, 40),
                ForeColor = System.Drawing.Color.FromArgb(232, 236, 243),
                Font = new System.Drawing.Font("Segoe UI", 9.5F),
                Padding = new System.Windows.Forms.Padding(7, 6, 7, 6),
                Renderer = new System.Windows.Forms.ToolStripProfessionalRenderer(
                    new TrayMenuColorTable())
            };

            var menuTitle = new System.Windows.Forms.ToolStripLabel("WINLENS")
            {
                Enabled = false,
                Font = new System.Drawing.Font("Segoe UI", 8.5F, System.Drawing.FontStyle.Bold),
                ForeColor = System.Drawing.Color.FromArgb(145, 160, 184),
                Padding = new System.Windows.Forms.Padding(12, 7, 12, 2),
                Margin = System.Windows.Forms.Padding.Empty
            };
            var menuHint = new System.Windows.Forms.ToolStripLabel("Select text, then tap or hold Ctrl")
            {
                Enabled = false,
                Font = new System.Drawing.Font("Segoe UI", 8F),
                ForeColor = System.Drawing.Color.FromArgb(145, 153, 167),
                Padding = new System.Windows.Forms.Padding(12, 0, 12, 7),
                Margin = System.Windows.Forms.Padding.Empty
            };

            _translateScreenTrayItem = new System.Windows.Forms.ToolStripMenuItem("Translate screen");
            _translateScreenTrayItem.Click += async (_, _) =>
                await RunTranslateAsync(regionSelect: false);

            _translateRegionTrayItem = new System.Windows.Forms.ToolStripMenuItem("Translate region");
            _translateRegionTrayItem.Click += async (_, _) =>
                await RunTranslateAsync(regionSelect: true);

            _translateSelectionTrayItem = new System.Windows.Forms.ToolStripMenuItem("Translate selection");
            _translateSelectionTrayItem.Click += async (_, _) =>
                await RunTranslateSelectionAsync();

            _lookupSelectionTrayItem = new System.Windows.Forms.ToolStripMenuItem("Look up selected word");
            _lookupSelectionTrayItem.Click += async (_, _) =>
                await RunDictionaryLookupAsync();

            var settingsItem = new System.Windows.Forms.ToolStripMenuItem("Settings");
            settingsItem.Click += (_, _) => OpenSettings();

            var exitItem = new System.Windows.Forms.ToolStripMenuItem("Exit");
            exitItem.Click += (_, _) => Application.Current.Shutdown();

            foreach (var item in new[]
            {
                _translateScreenTrayItem,
                _translateRegionTrayItem,
                _translateSelectionTrayItem,
                _lookupSelectionTrayItem,
                settingsItem,
                exitItem
            })
            {
                StyleTrayMenuItem(item);
            }

            _trayContextMenu.Items.AddRange(new System.Windows.Forms.ToolStripItem[]
            {
                menuTitle,
                menuHint,
                CreateTraySeparator(),
                _translateScreenTrayItem,
                _translateRegionTrayItem,
                CreateTraySeparator(),
                _translateSelectionTrayItem,
                _lookupSelectionTrayItem,
                CreateTraySeparator(),
                settingsItem,
                exitItem
            });
            _trayContextMenu.Opening += (_, _) => UpdateTrayMenuHints();

            _trayIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = _trayIconImage,
                Text = "WinLens — screen translator",
                ContextMenuStrip = _trayContextMenu,
                Visible = true
            };
            _trayIcon.MouseDoubleClick += OnTrayDoubleClick;
            return true;
        }
        catch (Exception ex)
        {
            SelectionCaptureDiagnostics.Write(
                $"tray initialization failed: {ex.GetType().FullName}: {ex.Message}{Environment.NewLine}{ex.StackTrace}");
            MessageBox.Show(
                "WinLens could not initialize its system tray icon. The application will close.\n\n" +
                ex.Message,
                "WinLens — startup error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return false;
        }
    }

    private static void StyleTrayMenuItem(System.Windows.Forms.ToolStripMenuItem item)
    {
        item.Padding = new System.Windows.Forms.Padding(12, 7, 14, 7);
        item.ForeColor = System.Drawing.Color.FromArgb(232, 236, 243);
        item.AutoSize = true;
    }

    private static System.Windows.Forms.ToolStripSeparator CreateTraySeparator() => new()
    {
        Margin = new System.Windows.Forms.Padding(9, 5, 9, 5),
        BackColor = System.Drawing.Color.FromArgb(28, 32, 40)
    };

    private sealed class TrayMenuColorTable : System.Windows.Forms.ProfessionalColorTable
    {
        public TrayMenuColorTable() => UseSystemColors = false;

        public override System.Drawing.Color ToolStripDropDownBackground =>
            System.Drawing.Color.FromArgb(28, 32, 40);
        public override System.Drawing.Color MenuBorder =>
            System.Drawing.Color.FromArgb(65, 74, 90);
        public override System.Drawing.Color MenuItemBorder =>
            System.Drawing.Color.FromArgb(55, 66, 84);
        public override System.Drawing.Color MenuItemSelected =>
            System.Drawing.Color.FromArgb(48, 59, 76);
        public override System.Drawing.Color MenuItemSelectedGradientBegin =>
            System.Drawing.Color.FromArgb(48, 59, 76);
        public override System.Drawing.Color MenuItemSelectedGradientEnd =>
            System.Drawing.Color.FromArgb(48, 59, 76);
        public override System.Drawing.Color MenuItemPressedGradientBegin =>
            System.Drawing.Color.FromArgb(58, 72, 94);
        public override System.Drawing.Color MenuItemPressedGradientMiddle =>
            System.Drawing.Color.FromArgb(58, 72, 94);
        public override System.Drawing.Color MenuItemPressedGradientEnd =>
            System.Drawing.Color.FromArgb(58, 72, 94);
        public override System.Drawing.Color SeparatorDark =>
            System.Drawing.Color.FromArgb(65, 74, 90);
        public override System.Drawing.Color SeparatorLight =>
            System.Drawing.Color.FromArgb(65, 74, 90);
        public override System.Drawing.Color ImageMarginGradientBegin =>
            System.Drawing.Color.FromArgb(28, 32, 40);
        public override System.Drawing.Color ImageMarginGradientMiddle =>
            System.Drawing.Color.FromArgb(28, 32, 40);
        public override System.Drawing.Color ImageMarginGradientEnd =>
            System.Drawing.Color.FromArgb(28, 32, 40);
    }

    private void ShowBalloonTip(
        string title, string message, System.Windows.Forms.ToolTipIcon icon)
    {
        try
        {
            if (_trayIcon is { Visible: true } tray)
                tray.ShowBalloonTip(5_000, title, message, icon);
        }
        catch (Exception ex)
        {
            SelectionCaptureDiagnostics.Write(
                $"tray balloon failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ---------------- Hotkeys ----------------

    /// <summary>
    /// (Re)registers both shortcuts from the current settings and reports which ones the
    /// OS accepted. Failure is not fatal and not shown here: the tray menu can trigger
    /// every action, so a shortcut another app already owns costs the user nothing.
    /// </summary>
    private (bool fullOk, bool regionOk) RegisterHotkeys()
    {
        _hotkey?.Dispose();
        _regionHotkey?.Dispose();
        _selectionHotkey?.Dispose();
        _dictionaryHotkey?.Dispose();

        var s = _settings.Current;

        _hotkey = new GlobalHotkey(this, FullScreenHotkeyId);
        _hotkey.Pressed += OnFullScreenHotkey;

        _regionHotkey = new GlobalHotkey(this, RegionHotkeyId);
        _regionHotkey.Pressed += OnRegionHotkey;

        _selectionHotkey = new GlobalHotkey(this, SelectionHotkeyId);
        _selectionHotkey.Pressed += OnSelectionHotkey;

        _dictionaryHotkey = new GlobalHotkey(this, DictionaryHotkeyId);
        _dictionaryHotkey.Pressed += OnDictionaryHotkey;

        _hotkeyLive = TryRegister(_hotkey, s.HotkeyModifiers, s.HotkeyKey, out _);
        _regionHotkeyLive = TryRegister(_regionHotkey, s.RegionHotkeyModifiers, s.RegionHotkeyKey, out _);
        // Deliberately distinct from the existing full-screen and region shortcuts.
        // A configurable binding will be added to Settings in a later pass.
        _selectionHotkeyLive = TryRegister(
            _selectionHotkey, HotkeyModifiers.Control | HotkeyModifiers.Shift, Key.Y,
            out _selectionHotkeyRegistrationError);
        _dictionaryHotkeyLive = TryRegister(
            _dictionaryHotkey, HotkeyModifiers.Control | HotkeyModifiers.Shift, Key.D,
            out _dictionaryHotkeyRegistrationError);
        return (_hotkeyLive, _regionHotkeyLive);
    }

    private static bool TryRegister(
        GlobalHotkey hotkey,
        HotkeyModifiers mods,
        Key key,
        out string? error)
    {
        try
        {
            hotkey.Register(mods, key);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Applies a shortcut pair, saving it only once the OS has actually accepted it.
    /// Previously the settings window saved first and registered second, so picking a
    /// combination another app owns left the user with no working shortcut AND the dead
    /// combination persisted across restarts.
    /// </summary>
    /// <returns>Which side (if any) the OS refused; on failure everything was rolled back.</returns>
    public HotkeyApplyResult TryApplyHotkeys(
        HotkeyModifiers fullMods, Key fullKey,
        HotkeyModifiers regionMods, Key regionKey)
    {
        var s = _settings.Current;
        var previous = (s.HotkeyModifiers, s.HotkeyKey, s.RegionHotkeyModifiers, s.RegionHotkeyKey);

        bool fullChanged   = (s.HotkeyModifiers, s.HotkeyKey) != (fullMods, fullKey);
        bool regionChanged = (s.RegionHotkeyModifiers, s.RegionHotkeyKey) != (regionMods, regionKey);

        s.HotkeyModifiers = fullMods;
        s.HotkeyKey = fullKey;
        s.RegionHotkeyModifiers = regionMods;
        s.RegionHotkeyKey = regionKey;

        var (fullOk, regionOk) = RegisterHotkeys();

        // Only roll back a change the OS refused. A shortcut that was ALREADY dead before
        // this edit (another app took it while WinLens was running) must not block the
        // user from editing the other one.
        if ((!fullChanged || fullOk) && (!regionChanged || regionOk))
        {
            _settings.Save(s);
            return new HotkeyApplyResult(true, false, false);
        }

        (s.HotkeyModifiers, s.HotkeyKey, s.RegionHotkeyModifiers, s.RegionHotkeyKey) = previous;
        RegisterHotkeys();
        return new HotkeyApplyResult(false, fullChanged && !fullOk, regionChanged && !regionOk);
    }

    /// <summary>
    /// Suspends both shortcuts while the settings window is capturing a new one —
    /// otherwise WM_HOTKEY swallows the keystroke before WPF ever sees it, and the user
    /// could never re-bind a combination to itself or type the other action's combination.
    /// </summary>
    public void SetHotkeysPaused(bool paused)
    {
        if (!paused)
        {
            RegisterHotkeys();
            return;
        }

        _hotkey?.Dispose();
        _regionHotkey?.Dispose();
        _selectionHotkey?.Dispose();
        _dictionaryHotkey?.Dispose();
        _hotkey = null;
        _regionHotkey = null;
        _selectionHotkey = null;
        _dictionaryHotkey = null;
        _hotkeyLive = false;
        _regionHotkeyLive = false;
        _selectionHotkeyLive = false;
        _dictionaryHotkeyLive = false;
    }

    private async void OnFullScreenHotkey() => await RunTranslateAsync(regionSelect: false);

    private async void OnRegionHotkey() => await RunTranslateAsync(regionSelect: true);

    private async void OnSelectionHotkey() => await RunTranslateSelectionAsync();

    private async void OnDictionaryHotkey() => await RunDictionaryLookupAsync();

    // ---------------- Floating selection actions ----------------

    private void OnTextSelectionChanged(SelectionCaptureResult? selection)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnTextSelectionChanged(selection)));
            return;
        }

        if (_busy || _settingsWindow is { IsVisible: true })
        {
            CloseSelectionActionPopup();
            return;
        }

        if (selection is null || string.IsNullOrWhiteSpace(selection.Text))
        {
            // Sumatra may emit transient empty UIA events even though its clipboard
            // selection is still valid. Keep that snapshot until a later selection
            // capture or a foreground-app change invalidates it.
            if (_lastObservedSelection is { } observed &&
                IsSumatraPdfProcess(observed.ProcessId) &&
                GetForegroundProcessId() == observed.ProcessId)
            {
                return;
            }

            _lastObservedSelection = null;
            CloseSelectionActionPopup();
            return;
        }

        _lastObservedSelection = selection;
        _lastObservedSelectionUtc = DateTime.UtcNow;

        if (_selectionActionPopup is { IsVisible: true } existing &&
            existing.Selection.ProcessId == selection.ProcessId &&
            string.Equals(existing.Selection.Text, selection.Text, StringComparison.Ordinal) &&
            (existing.Selection.Bounds == selection.Bounds ||
             IsSumatraPdfProcess(selection.ProcessId)))
        {
            // Sumatra's clipboard fallback has no text-range geometry. Reuse the
            // visible action bar when repeated notifications describe the same text.
            return;
        }

        // Do not interfere with ordinary selection workflows. A standalone Ctrl
        // tap or sustained Ctrl press is the explicit reveal gesture; chords remain untouched.
        if (!IsControlGestureActive())
        {
            CloseSelectionActionPopup();
            return;
        }

        CloseSelectionActionPopup();

        SelectionActionWindow? popup = null;
        try
        {
            SelectionCaptureDiagnostics.Write(
                $"action-popup: create requested; pid={selection.ProcessId}; source={selection.Source}; " +
                $"length={selection.Text.Length}; hasBounds={selection.Bounds is not null}");

            popup = new SelectionActionWindow(selection);
            _selectionActionPopup = popup;
            popup.TranslateRequested += captured =>
            {
                if (ReferenceEquals(_selectionActionPopup, popup))
                    _selectionActionPopup = null;
                _ = RunTranslateSelectionAsync(captured);
            };
            popup.DictionaryLookupRequested += captured =>
            {
                if (ReferenceEquals(_selectionActionPopup, popup))
                    _selectionActionPopup = null;

                // Let the action-bar HWND finish closing before opening the larger
                // dictionary window. The selection snapshot is already captured.
                Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                {
                    SelectionCaptureDiagnostics.Write(
                        $"dictionary: words action dispatched; pid={captured.ProcessId}; " +
                        $"length={captured.Text.Length}; source={captured.Source}");
                    _ = RunDictionaryLookupAsync(captured);
                }));
            };
            popup.Closed += (_, _) =>
            {
                if (ReferenceEquals(_selectionActionPopup, popup))
                    _selectionActionPopup = null;
            };

            popup.ShowNearSelection();
            SelectionCaptureDiagnostics.Write("action-popup: shown");
        }
        catch (Exception ex)
        {
            if (popup is not null && ReferenceEquals(_selectionActionPopup, popup))
                _selectionActionPopup = null;

            SelectionCaptureDiagnostics.Write(
                $"action-popup pipeline failed: {ex.GetType().FullName}: {ex.Message}" +
                $"{Environment.NewLine}{ex.StackTrace}");
            try { popup?.Close(); }
            catch { /* best-effort cleanup after a failed HWND creation */ }
        }
    }

    private void OnControlTapped()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(OnControlTapped));
            return;
        }

        if (_busy || _settingsWindow is { IsVisible: true })
            return;

        if (_selectionActionPopup is { IsVisible: true } existing &&
            existing.Selection.ProcessId == GetForegroundProcessId() &&
            DateTime.UtcNow - _lastObservedSelectionUtc <= TimeSpan.FromSeconds(3))
        {
            SelectionCaptureDiagnostics.Write(
                "control-tap: skipped duplicate capture because the action bar is already visible");
            return;
        }

        _lastControlTappedUtc = DateTime.UtcNow;
        _ = CaptureSelectionAfterControlTapAsync();
    }

    private async Task CaptureSelectionAfterControlTapAsync()
    {
        if (_selectionCaptureInProgress)
        {
            _controlTapCapturePending = true;
            return;
        }

        int processId = GetForegroundProcessId();
        if (processId == 0 || processId == Environment.ProcessId)
            return;

        _selectionCaptureInProgress = true;
        try
        {
            SelectionCaptureDiagnostics.Write($"control-tap: capture requested; pid={processId}");

            SelectionCaptureResult? selected = null;
            bool isSumatra = IsSumatraPdfProcess(processId);

            if (isSumatra)
            {
                // Sumatra's custom Document provider may not expose a usable TextPattern
                // selection. Clipboard copy is the most reliable source for that viewer.
                selected = await _clipboardSelectionCapture.TryCaptureAsync(
                    expectedProcessId: processId);
                SelectionCaptureDiagnostics.Write(
                    $"control-tap: Sumatra clipboard result length={selected?.Text.Length ?? 0}");
                selected ??= await _selectionCapture.TryCaptureAsync();
            }
            else
            {
                // Reuse a fresh UIA snapshot when the browser/provider already delivered
                // it. This avoids an unnecessary synthetic Ctrl+C and clipboard round-trip.
                if (_lastObservedSelection is { } cached &&
                    cached.ProcessId == processId &&
                    string.Equals(cached.Source, "uia-text-selection", StringComparison.Ordinal) &&
                    DateTime.UtcNow - _lastObservedSelectionUtc <= TimeSpan.FromSeconds(5))
                {
                    selected = cached;
                    SelectionCaptureDiagnostics.Write(
                        $"control-tap: reused UIA snapshot; length={selected.Text.Length}");
                }

                // Some browsers do not raise TextSelectionChanged. Query the focused
                // provider directly before falling back to the clipboard.
                selected ??= await _selectionCapture.TryCaptureAsync();
                if (selected?.ProcessId != processId)
                    selected = null;

                if (selected is null)
                {
                    selected = await _clipboardSelectionCapture.TryCaptureAsync(
                        expectedProcessId: processId);
                    SelectionCaptureDiagnostics.Write(
                        $"control-tap: browser clipboard fallback length={selected?.Text.Length ?? 0}");
                }
            }

            if (selected is not null &&
                _lastObservedSelection is { } geometry &&
                geometry.ProcessId == selected.ProcessId &&
                selected.Bounds is null &&
                geometry.Bounds is not null)
            {
                selected = selected with { Bounds = geometry.Bounds };
            }

            if (selected is null ||
                string.IsNullOrWhiteSpace(selected.Text) ||
                selected.ProcessId != processId ||
                GetForegroundProcessId() != processId)
            {
                SelectionCaptureDiagnostics.Write(
                    $"control-tap: no usable selection; pid={processId}; source={selected?.Source ?? "none"}");
                return;
            }

            _lastObservedSelection = selected;
            _lastObservedSelectionUtc = DateTime.UtcNow;
            _lastControlTappedUtc = DateTime.UtcNow;
            SelectionCaptureDiagnostics.Write(
                $"control-tap: selection captured; source={selected.Source}; " +
                $"length={selected.Text.Length}; hasBounds={selected.Bounds is not null}");
            OnTextSelectionChanged(selected);
        }
        catch (Exception ex)
        {
            SelectionCaptureDiagnostics.Write(
                $"Ctrl selection capture failed: {ex.GetType().FullName}: {ex.Message}" +
                $"{Environment.NewLine}{ex.StackTrace}");
        }
        finally
        {
            _selectionCaptureInProgress = false;
            if (_controlTapCapturePending)
            {
                _controlTapCapturePending = false;
                _ = CaptureSelectionAfterControlTapAsync();
            }
        }
    }

    private void OnControlHeld()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(OnControlHeld));
            return;
        }

        if (_busy || _settingsWindow is { IsVisible: true } ||
            _controlKeyMonitor?.IsStandaloneControlDown != true)
        {
            return;
        }

        if (_selectionCaptureInProgress)
            return;

        _ = CaptureSelectionWhileControlHeldAsync();
    }

    private async Task CaptureSelectionWhileControlHeldAsync()
    {
        int processId = GetForegroundProcessId();
        if (processId == 0 || processId == Environment.ProcessId)
            return;

        _selectionCaptureInProgress = true;
        try
        {
            SelectionCaptureResult? selected = null;

            // Reuse a fresh browser UIA selection immediately. Sumatra does not
            // reliably expose that provider, so send C while the physical Ctrl
            // remains down and read the clipboard without releasing Ctrl.
            if (_lastObservedSelection is { } cached &&
                cached.ProcessId == processId &&
                string.Equals(cached.Source, "uia-text-selection", StringComparison.Ordinal) &&
                DateTime.UtcNow - _lastObservedSelectionUtc <= TimeSpan.FromSeconds(5))
            {
                selected = cached;
            }
            else
            {
                selected = await _clipboardSelectionCapture.TryCaptureAsync(
                    expectedProcessId: processId,
                    controlAlreadyDown: true);
                selected ??= await _selectionCapture.TryCaptureAsync();
            }

            if (selected is null ||
                string.IsNullOrWhiteSpace(selected.Text) ||
                selected.ProcessId != processId ||
                GetForegroundProcessId() != processId)
            {
                SelectionCaptureDiagnostics.Write(
                    $"control-held: no selection captured; pid={processId}");
                return;
            }

            if (selected.Bounds is null &&
                _lastObservedSelection is { } geometry &&
                geometry.ProcessId == selected.ProcessId)
            {
                selected = selected with { Bounds = geometry.Bounds };
            }

            _lastObservedSelection = selected;
            _lastObservedSelectionUtc = DateTime.UtcNow;
            _lastControlTappedUtc = DateTime.UtcNow;
            SelectionCaptureDiagnostics.Write(
                $"control-held: selection captured; source={selected.Source}; " +
                $"length={selected.Text.Length}; hasBounds={selected.Bounds is not null}");
            OnTextSelectionChanged(selected);
        }
        catch (Exception ex)
        {
            SelectionCaptureDiagnostics.Write(
                $"control-held capture failed: {ex.GetType().FullName}: {ex.Message}" +
                $"{Environment.NewLine}{ex.StackTrace}");
        }
        finally
        {
            _selectionCaptureInProgress = false;
            if (_controlTapCapturePending)
            {
                _controlTapCapturePending = false;
                _ = CaptureSelectionAfterControlTapAsync();
            }
        }
    }

    private bool IsControlGestureActive() =>
        (_controlKeyMonitor?.IsStandaloneControlDown == true) ||
        DateTime.UtcNow - _lastControlTappedUtc <= TimeSpan.FromSeconds(3);

    private void OnGlobalLeftButtonReleased(
        int processId, IntPtr hitWindow, Point mousePoint)
    {
        if (!IsSumatraPdfProcess(processId))
            return;

        // Remember the last Sumatra canvas hit for its UIA polling fallback. The
        // Ctrl-tap handler owns selection capture for all apps, including Sumatra,
        // so we do not race two synthetic Ctrl+C operations on the shared clipboard.
        _lastSumatraHitWindow = hitWindow;
        _lastSumatraMousePoint = mousePoint;
    }

    private async void OnSumatraSelectionPollTick(object? sender, EventArgs e)
    {
        if (_sumatraSelectionPollInProgress ||
            _busy ||
            _settingsWindow is { IsVisible: true })
        {
            return;
        }

        int processId = GetForegroundProcessId();

        // A selection snapshot is only valid while its source application remains
        // foreground. This also dismisses an action bar after Alt+Tab.
        if (_lastObservedSelection is { } observedSelection &&
            processId != observedSelection.ProcessId)
        {
            _lastObservedSelection = null;
            if (_selectionActionPopup?.Selection.ProcessId == observedSelection.ProcessId)
                CloseSelectionActionPopup();
        }

        if (processId != _lastObservedForegroundProcessId)
        {
            _lastObservedForegroundProcessId = processId;
            string processName = "unknown";
            try
            {
                using var foregroundProcess = Process.GetProcessById(processId);
                processName = foregroundProcess.ProcessName;
            }
            catch (Exception ex) when (
                ex is ArgumentException or InvalidOperationException or
                System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                if (processId == 0)
                    processName = "none";
            }

            SelectionCaptureDiagnostics.Write(
                $"foreground changed: pid={processId}, name={processName}");
        }

        if (processId == 0 || !IsSumatraPdfProcess(processId))
            return;

        _sumatraSelectionPollInProgress = true;
        try
        {
            if (_lastSumatraHitWindow == IntPtr.Zero)
                return;

            var capture = await _selectionCapture.TryCaptureFromWindowAsync(
                _lastSumatraHitWindow, _lastSumatraMousePoint, processId);
            var selection = capture.Selection;

            if (!capture.IsDocument || selection is null ||
                selection.ProcessId != processId ||
                string.IsNullOrWhiteSpace(selection.Text))
            {
                _sumatraPollCandidateKey = null;
                _sumatraPollStableCount = 0;
                _lastPublishedSumatraSelectionKey = null;

                bool keepClipboardFallbackPopup =
                    _selectionActionPopup is { } currentPopup &&
                    currentPopup.Selection.ProcessId == processId &&
                    string.Equals(currentPopup.Selection.Source, "clipboard-copy-selection",
                        StringComparison.Ordinal);

                if (_selectionActionPopup is not null &&
                    _selectionActionPopup.Selection.ProcessId == processId &&
                    !keepClipboardFallbackPopup)
                {
                    CloseSelectionActionPopup();
                }

                if (DateTime.UtcNow - _lastSumatraPollDiagnosticUtc > TimeSpan.FromSeconds(5))
                {
                    SelectionCaptureDiagnostics.Write(
                        $"poll: foreground Sumatra pid={processId}; UIA selection empty; " +
                        $"hwnd=0x{_lastSumatraHitWindow.ToInt64():X}; trace={capture.Trace}");
                    _lastSumatraPollDiagnosticUtc = DateTime.UtcNow;
                }

                return;
            }

            string key = BuildSelectionFingerprint(selection);
            if (string.Equals(key, _sumatraPollCandidateKey, StringComparison.Ordinal))
            {
                _sumatraPollStableCount++;
            }
            else
            {
                _sumatraPollCandidateKey = key;
                _sumatraPollStableCount = 1;
            }

            // Require two consecutive matching snapshots so the action bar does not
            // appear while the user is still dragging across the page.
            if (_sumatraPollStableCount < 2 ||
                string.Equals(key, _lastPublishedSumatraSelectionKey, StringComparison.Ordinal))
            {
                return;
            }

            _lastPublishedSumatraSelectionKey = key;
            SelectionCaptureDiagnostics.Write(
                $"poll: stable UIA selection captured; pid={processId}, " +
                $"length={selection.Text.Length}, control={selection.ControlType ?? "unknown"}, " +
                $"bounds={(selection.Bounds is Rect b ? $"{b.X:0},{b.Y:0},{b.Width:0},{b.Height:0}" : "none")}");
            OnTextSelectionChanged(selection);
        }
        catch (Exception ex)
        {
            SelectionCaptureDiagnostics.Write(
                $"poll error: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _sumatraSelectionPollInProgress = false;
        }
    }

    private static string BuildSelectionFingerprint(SelectionCaptureResult selection)
    {
        if (selection.Bounds is not Rect bounds)
            return selection.Text;

        return $"{selection.Text}\\u001f{Math.Round(bounds.X)}," +
               $"{Math.Round(bounds.Y)},{Math.Round(bounds.Width)},{Math.Round(bounds.Height)}";
    }

    private static int GetForegroundProcessId()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return 0;

        _ = GetWindowThreadProcessId(hwnd, out uint processId);
        return processId <= int.MaxValue ? (int)processId : 0;
    }

    private void CloseSelectionActionPopup()
    {
        if (_selectionActionPopup is null)
            return;

        var popup = _selectionActionPopup;
        _selectionActionPopup = null;
        try { popup.Close(); }
        catch (Exception ex)
        {
            SelectionCaptureDiagnostics.Write(
                $"action-popup close failed: {ex.GetType().FullName}: {ex.Message}");
        }
    }

    // ---------------- Entry points ----------------

    public void ShowSettings() => OpenSettings();

    public void TranslateNow() => _ = RunTranslateAsync(regionSelect: false);

    private void OnTrayDoubleClick(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        if (e.Button == System.Windows.Forms.MouseButtons.Left)
            OpenSettings();
    }

    /// <summary>
    /// Refresh the native menu's shortcut labels immediately before it opens.
    /// </summary>
    private void UpdateTrayMenuHints()
    {
        var s = _settings.Current;
        if (_translateScreenTrayItem is not null)
            _translateScreenTrayItem.ShortcutKeyDisplayString = _hotkeyLive
                ? HotkeyText.Format(s.HotkeyModifiers, s.HotkeyKey) : "";
        if (_translateRegionTrayItem is not null)
            _translateRegionTrayItem.ShortcutKeyDisplayString = _regionHotkeyLive
                ? HotkeyText.Format(s.RegionHotkeyModifiers, s.RegionHotkeyKey) : "";
        if (_translateSelectionTrayItem is not null)
            _translateSelectionTrayItem.ShortcutKeyDisplayString = _selectionHotkeyLive
                ? "Ctrl+Shift+Y" : "快捷键未注册";
        if (_lookupSelectionTrayItem is not null)
            _lookupSelectionTrayItem.ShortcutKeyDisplayString = _dictionaryHotkeyLive
                ? "Ctrl+Shift+D" : "快捷键未注册";
    }

    private async void OnTranslateNow(object sender, RoutedEventArgs e)
        => await RunTranslateAsync(regionSelect: false);

    private async void OnTranslateRegion(object sender, RoutedEventArgs e)
        => await RunTranslateAsync(regionSelect: true);

    private async void OnTranslateSelection(object sender, RoutedEventArgs e)
        => await RunTranslateSelectionAsync();

    private async void OnLookUpSelection(object sender, RoutedEventArgs e)
        => await RunDictionaryLookupAsync();

    /// <summary>
    /// Captures the active application's native text selection and sends it through the
    /// existing translation backend. If UI Automation cannot read the selection, try the
    /// clipboard-copy fallback before directing the user to region OCR.
    /// </summary>
    private async Task RunTranslateSelectionAsync(SelectionCaptureResult? capturedSelection = null)
    {
        CloseSelectionActionPopup();
        if (_busy)
            return;

        _busy = true;
        try
        {
            SelectionCaptureResult? selected = capturedSelection;
            if (selected is null)
            {
                selected = await _selectionCapture.TryCaptureAsync();
                selected ??= await _clipboardSelectionCapture.TryCaptureAsync();
            }
            if (selected is null)
            {
                ShowBalloonTip(
                    "WinLens",
                    "Could not read selected text. Try selecting text again, or use Ctrl+Shift+R for region OCR.",
                    System.Windows.Forms.ToolTipIcon.Info);
                return;
            }

            _selectionPopup?.Close();
            var popup = new SelectionTranslationWindow(selected.Text, selected.Bounds);
            _selectionPopup = popup;
            popup.Closed += (_, _) =>
            {
                if (ReferenceEquals(_selectionPopup, popup))
                    _selectionPopup = null;
            };
            popup.ShowNearSelection();

            try
            {
                var translated = await _translator.TranslateAsync(
                    selected.Text,
                    _settings.Current.TargetLanguage);
                popup.SetTranslation(translated);
            }
            catch (Exception ex)
            {
                popup.SetError(ex.Message);
            }
        }
        catch (Exception ex)
        {
            ShowBalloonTip("WinLens", $"Selection translation failed: {ex.Message}", System.Windows.Forms.ToolTipIcon.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// Looks up the selected word or short phrase. It uses the same native selection
    /// and clipboard fallback providers as selection translation.
    /// </summary>
    private async Task RunDictionaryLookupAsync(SelectionCaptureResult? capturedSelection = null)
    {
        CloseSelectionActionPopup();
        if (_busy)
        {
            SelectionCaptureDiagnostics.Write("dictionary: ignored because another operation is busy");
            ShowBalloonTip("WinLens", "WinLens is busy. Try the dictionary action again in a moment.",
                System.Windows.Forms.ToolTipIcon.Info);
            return;
        }

        _busy = true;
        SelectionCaptureDiagnostics.Write(
            $"dictionary: lookup started; hasCapturedSelection={capturedSelection is not null}; " +
            $"pid={capturedSelection?.ProcessId ?? 0}; source={capturedSelection?.Source ?? "none"}");
        try
        {
            SelectionCaptureResult? selected = capturedSelection;

            // Keyboard invocation still captures from the focused app. A floating-menu
            // invocation uses its saved snapshot because the click may move focus away
            // from the original text provider.
            if (selected is null)
            {
                var uiAutomationSelection = await _selectionCapture.TryCaptureAsync();

                // SumatraPDF's UIA Document provider can occasionally return a stale or
                // mismatched TextPattern range. For keyboard lookup, prefer Ctrl+C's
                // exact selection text in SumatraPDF, while keeping UIA as a fallback.
                if (uiAutomationSelection is not null &&
                    IsSumatraPdfProcess(uiAutomationSelection.ProcessId))
                {
                    selected = await _clipboardSelectionCapture.TryCaptureAsync(
                        expectedProcessId: uiAutomationSelection.ProcessId);
                    selected ??= uiAutomationSelection;
                }
                else
                {
                    selected = uiAutomationSelection ??
                        await _clipboardSelectionCapture.TryCaptureAsync();
                }
            }

            if (selected is null || string.IsNullOrWhiteSpace(selected.Text))
            {
                SelectionCaptureDiagnostics.Write("dictionary: no selection text available");
                ShowBalloonTip(
                    "WinLens",
                    "Could not read selected text. Select a word or short phrase and try Ctrl+Shift+D again.",
                    System.Windows.Forms.ToolTipIcon.Info);
                return;
            }

            string term = selected.Text.Trim();
            SelectionCaptureDiagnostics.Write(
                $"dictionary: selected term accepted; length={term.Length}; source={selected.Source}");
            if (term.Length > 100 || term.Any(char.IsControl))
            {
                ShowBalloonTip(
                    "WinLens",
                    "Dictionary lookup supports a word or short phrase (up to 100 characters).",
                    System.Windows.Forms.ToolTipIcon.Info);
                return;
            }

            _dictionaryPopup?.Close();
            var popup = new DictionaryLookupWindow(
                term,
                selected.Bounds,
                SecretStore.Unprotect(_settings.Current.MerriamWebsterKeyProtected),
                SecretStore.Unprotect(_settings.Current.MerriamWebsterThesaurusKeyProtected),
                selected.Source);
            _dictionaryPopup = popup;
            popup.Closed += (_, _) =>
            {
                if (ReferenceEquals(_dictionaryPopup, popup))
                    _dictionaryPopup = null;
            };

            popup.ShowNearSelection();
            popup.Activate();
            SelectionCaptureDiagnostics.Write(
                $"dictionary: lookup window shown; termLength={term.Length}");
            await popup.LoadEntryAsync();
            SelectionCaptureDiagnostics.Write("dictionary: entry loading completed");
        }
        catch (Exception ex)
        {
            SelectionCaptureDiagnostics.Write(
                $"dictionary: lookup failed: {ex.GetType().FullName}: {ex.Message}" +
                $"{Environment.NewLine}{ex.StackTrace}");
            ShowBalloonTip("WinLens", $"Dictionary lookup failed: {ex.Message}", System.Windows.Forms.ToolTipIcon.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private static bool IsSumatraPdfProcess(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName.StartsWith("SumatraPDF", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void OpenSettings()
    {
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow(
                _settings,
                // Settings hides itself before calling this; bring it back afterwards.
                onTranslate: () => _ = RunTranslateAsync(regionSelect: false, reopenSettings: true),
                onTranslateRegion: () => _ = RunTranslateAsync(regionSelect: true, reopenSettings: true),
                onApplyHotkeys: TryApplyHotkeys,
                onHotkeyCapturePaused: SetHotkeysPaused,
                onEngineChanged: () => _translator.Configure(_settings.Current.ToEngineOptions()),
                onTestEngine: options => _translator.TestAsync(options, _settings.Current.TargetLanguage));
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        }
        else
        {
            _settingsWindow.Show();
            if (_settingsWindow.WindowState == WindowState.Minimized)
                _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Activate();
        }
    }

    // ---------------- Capture + translate ----------------

    /// <param name="reopenSettings">
    /// The settings window was hidden by the caller and should come back once the cycle ends.
    /// </param>
    private async Task RunTranslateAsync(bool regionSelect, bool reopenSettings = false)
    {
        if (_busy)
        {
            if (reopenSettings) _settingsWindow?.Show();
            return;
        }
        _busy = true;
        CloseSelectionActionPopup();
        LoadingOverlay? loading = null;
        OverlayWindow? overlay = null;
        System.Drawing.Bitmap? ownedBitmap = null;
        bool restoreSettings = reopenSettings;
        using var cancel = new CancellationTokenSource();
        GlobalHotkey? escape = null;
        try
        {
            // Close the native-selection popup too, so OCR never captures our own UI.
            if (_selectionPopup is { IsVisible: true })
            {
                _selectionPopup.Close();
                _selectionPopup = null;
                await Task.Delay(100);
            }
            if (_dictionaryPopup is { IsVisible: true })
            {
                _dictionaryPopup.Close();
                _dictionaryPopup = null;
                await Task.Delay(100);
            }

            // A still-open overlay must not end up in the new screenshot — we'd OCR our
            // own translation. Close it and give it a beat to leave the screen.
            if (_overlay != null)
            {
                // Its Closed handler would bring the settings window back only for us to
                // hide it again below (a visible flash): take over that duty instead.
                _replacingOverlay = true;
                try { _overlay.Close(); }
                finally { _replacingOverlay = false; }
                _overlay = null;
                if (_settingsOwedBack)
                {
                    _settingsOwedBack = false;
                    restoreSettings = true;
                }
                await Task.Delay(160);
            }

            // Make sure our own settings window isn't captured in the screenshot.
            // Checked after the overlay closes, because closing it can bring the
            // settings window back (see the Closed handler below).
            if (_settingsWindow is { IsVisible: true })
            {
                restoreSettings = true;
                _settingsWindow.Hide();
                await Task.Delay(160);
            }

            DRectangle area;
            if (regionSelect)
            {
                var selector = new RegionSelectionWindow();
                selector.ShowDialog();
                if (selector.SelectedRegion is not DRectangle selected)
                    return; // cancelled, or the drag was too small to be meaningful

                // Let the selection chrome fully vanish before the screenshot, or its
                // dimming leaks into the captured pixels.
                await Task.Delay(120);
                area = selected;
            }
            else
            {
                // Always exactly one monitor — the one the cursor is on. Capturing the
                // whole desktop would put the overlay on top of screens the user is still
                // working on, which is the problem this whole path exists to avoid.
                area = ScreenCapture.MonitorBoundsAt(ScreenCapture.CursorPosition);
            }

            var capture = ScreenCapture.CaptureRegion(area);
            ownedBitmap = capture.Bitmap; // ours to dispose until the overlay takes it

            // Show the spinner only after the capture, so it isn't in the screenshot.
            loading = new LoadingOverlay();
            loading.ShowCenteredOn(capture.Bounds);

            // Esc cancels while we wait (a slow local model can take a while). The spinner
            // never takes focus, so the key has to be caught system-wide — and released
            // again before the overlay opens, which handles Esc itself.
            escape = new GlobalHotkey(this, CancelHotkeyId);
            escape.Pressed += () => cancel.Cancel();
            try { escape.Register(HotkeyModifiers.None, Key.Escape); }
            catch (InvalidOperationException) { /* another app holds Esc: no cancel this time */ }

            var blocks = await _ocr.RecognizeAsync(
                capture.Bitmap, _settings.Current.SourceLanguage, _settings.Current.GroupParagraphs);
            cancel.Token.ThrowIfCancellationRequested();
            if (blocks.Count == 0)
            {
                ownedBitmap.Dispose();
                ownedBitmap = null;
                MemoryHygiene.Trim();
                ShowBalloonTip("WinLens", "No text found in the captured area.", System.Windows.Forms.ToolTipIcon.Info);
                return;
            }

            var target = _settings.Current.TargetLanguage;
            await TranslateBlocksAsync(blocks, target, cancel.Token);
            escape.Dispose();
            escape = null;

            // Never spills onto a monitor we did not capture (see OverlayLayout).
            var windowBounds = OverlayLayout.WindowBounds(
                capture.Bounds, ScreenCapture.AllMonitorBounds(), regionSelect);

            overlay = new OverlayWindow(
                capture.Bitmap,
                capture.Bounds,
                windowBounds,
                blocks,
                _translator,
                target,
                onTargetLangChanged: code =>
                {
                    _settings.Current.TargetLanguage = code;
                    LanguagePicker.RecordRecent(_settings.Current, code);
                    _settings.Save(_settings.Current);
                },
                recentTargets: _settings.Current.RecentLanguages);
            ownedBitmap = null; // the overlay disposes the screenshot on Closed

            bool bringSettingsBack = restoreSettings;
            var shown = overlay;
            shown.Closed += (_, _) =>
            {
                if (ReferenceEquals(_overlay, shown))
                    _overlay = null;
                if (!bringSettingsBack) return;
                if (_replacingOverlay) _settingsOwedBack = true;
                else _settingsWindow?.Show();
            };

            loading.Close();
            loading = null;
            _overlay = overlay;
            overlay.Show();

            WarnIfNothingChanged(blocks, target);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Cancelled with Esc: the finally block cleans up, nothing to report.
        }
        catch (Exception ex)
        {
            // Clear our own windows first: the spinner must not sit over the message, and an
            // overlay that failed while loading would otherwise stay open, invisible
            // (opacity 0) and holding the screenshot.
            loading?.Close();
            loading = null;
            if (overlay != null)
            {
                try { overlay.Close(); } catch { /* already torn down */ }
            }

            MessageBox.Show(ex.Message, "WinLens — error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            escape?.Dispose();
            ownedBitmap?.Dispose(); // reached only when the overlay never took ownership
            loading?.Close();
            if (restoreSettings && _overlay == null)
                _settingsWindow?.Show(); // no overlay took over (no text / error)
            _busy = false;
        }
    }

    private async Task TranslateBlocksAsync(
        System.Collections.Generic.List<OcrBlock> blocks, string target, CancellationToken ct)
    {
        var translated = await _translator.TranslateManyAsync(
            blocks.Select(b => new TranslationRequest(b.OriginalText, b.DetectedLanguage)).ToArray(),
            target, ct);
        for (int i = 0; i < blocks.Count; i++)
            blocks[i].TranslatedText = translated[i];
    }

    /// <summary>
    /// When both translation backends fail, TranslateAsync returns the input unchanged, so
    /// the overlay renders the ORIGINAL text and looks like it simply stopped working.
    /// Say so instead. Requires every line to be unchanged (a few identical lines are
    /// normal — numbers, names, punctuation) and enough lines to be meaningful.
    /// </summary>
    private void WarnIfNothingChanged(System.Collections.Generic.List<OcrBlock> blocks, string target)
    {
        if (blocks.Sum(b => Math.Max(1, b.LineRects.Count)) < 4) return;
        if (blocks.Any(b => !string.Equals(b.TranslatedText, b.OriginalText, StringComparison.Ordinal)))
            return;

        ShowBalloonTip(
            "WinLens",
            $"Nothing changed — the text may already be in {LanguageList.LabelFor(target)}, "
            + "or the translation service is unreachable.",
            System.Windows.Forms.ToolTipIcon.Warning);
    }

    private void OnExit(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    public void Dispose()
    {
        if (_sumatraSelectionPollTimer is not null)
        {
            _sumatraSelectionPollTimer.Stop();
            _sumatraSelectionPollTimer.Tick -= OnSumatraSelectionPollTick;
            _sumatraSelectionPollTimer = null;
        }
        _textSelectionMonitor?.Dispose();
        _textSelectionMonitor = null;
        _leftMouseReleaseMonitor?.Dispose();
        _leftMouseReleaseMonitor = null;
        _controlKeyMonitor?.Dispose();
        _controlKeyMonitor = null;
        _lastObservedSelection = null;
        _lastObservedSelectionUtc = DateTime.MinValue;
        CloseSelectionActionPopup();
        _hotkey?.Dispose();
        _regionHotkey?.Dispose();
        _selectionHotkey?.Dispose();
        _dictionaryHotkey?.Dispose();
        _selectionPopup?.Close();
        _dictionaryPopup?.Close();
        _translator.Dispose();
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.ContextMenuStrip = null;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _trayContextMenu?.Dispose();
        _trayContextMenu = null;
        _trayIconImage?.Dispose();
        _trayIconImage = null;
    }
}
