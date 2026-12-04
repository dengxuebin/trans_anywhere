using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace WinLens.Services.SelectionCapture;

/// <summary>
/// Watches UI Automation text-selection changes across desktop applications and
/// publishes a stable snapshot of the current selection. Providers that do not
/// expose TextPattern selection events simply do not produce a floating action menu;
/// the existing global shortcuts remain available as a fallback.
/// </summary>
public sealed class TextSelectionMonitor : IDisposable
{
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(280);

    private readonly UiAutomationSelectionCapture _capture;
    private readonly object _sync = new();
    private AutomationEventHandler? _handler;
    private CancellationTokenSource? _pendingCapture;
    private bool _disposed;

    public event Action<SelectionCaptureResult?>? SelectionChanged;

    public TextSelectionMonitor(UiAutomationSelectionCapture capture)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
    }

    /// <summary>
    /// Starts listening for TextPattern selection changes on the desktop.
    /// Returns false with an explanatory error if UI Automation cannot subscribe.
    /// </summary>
    public bool Start(out string? error)
    {
        lock (_sync)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(TextSelectionMonitor));
            if (_handler is not null)
            {
                error = null;
                return true;
            }

            try
            {
                _handler = OnTextSelectionChanged;
                Automation.AddAutomationEventHandler(
                    TextPattern.TextSelectionChangedEvent,
                    AutomationElement.RootElement,
                    TreeScope.Subtree,
                    _handler);
                error = null;
                return true;
            }
            catch (Exception ex) when (IsRecoverableAutomationException(ex))
            {
                _handler = null;
                error = ex.Message;
                return false;
            }
        }
    }

    private void OnTextSelectionChanged(object sender, AutomationEventArgs e)
    {
        if (sender is not AutomationElement element)
            return;

        try
        {
            // Ignore events raised by WinLens itself (for example, its own text boxes).
            if (element.Current.ProcessId == Environment.ProcessId)
                return;
        }
        catch (Exception ex) when (IsRecoverableAutomationException(ex))
        {
            return;
        }

        CancellationTokenSource pending;
        lock (_sync)
        {
            if (_disposed)
                return;

            _pendingCapture?.Cancel();
            pending = new CancellationTokenSource();
            _pendingCapture = pending;
        }

        _ = CaptureAfterDebounceAsync(element, pending);
    }

    private async Task CaptureAfterDebounceAsync(
        AutomationElement element,
        CancellationTokenSource pending)
    {
        CancellationToken token = pending.Token;
        try
        {
            // Drag-selection providers can raise many events while the range grows.
            // Read only after the selection has been quiet briefly.
            await Task.Delay(DebounceDelay, token).ConfigureAwait(false);
            var selection = await _capture.TryCaptureFromElementAsync(element, token)
                .ConfigureAwait(false);

            if (token.IsCancellationRequested)
                return;

            SelectionChanged?.Invoke(selection);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A newer selection superseded this event.
        }
        catch (Exception ex) when (IsRecoverableAutomationException(ex))
        {
            // A provider may disappear while the user switches applications.
            if (!token.IsCancellationRequested)
                SelectionChanged?.Invoke(null);
        }
        catch (Exception ex)
        {
            // Never let an unexpected provider / event-subscriber exception escape an
            // unobserved background capture task and terminate the tray process.
            SelectionCaptureDiagnostics.Write(
                $"text-selection capture task failed: {ex.GetType().FullName}: {ex.Message}" +
                $"{Environment.NewLine}{ex.StackTrace}");
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_pendingCapture, pending))
                    _pendingCapture = null;
            }
            pending.Dispose();
        }
    }

    public void Dispose()
    {
        AutomationEventHandler? handler;
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            handler = _handler;
            _handler = null;
            _pendingCapture?.Cancel();
            _pendingCapture = null;
        }

        if (handler is not null)
        {
            try
            {
                Automation.RemoveAutomationEventHandler(
                    TextPattern.TextSelectionChangedEvent,
                    AutomationElement.RootElement,
                    handler);
            }
            catch (Exception ex) when (IsRecoverableAutomationException(ex))
            {
                // Shutdown is best-effort; WPF is already tearing down.
            }
        }

        SelectionChanged = null;
    }

    private static bool IsRecoverableAutomationException(Exception ex) =>
        ex is ElementNotAvailableException or
            InvalidOperationException or
            COMException or
            UnauthorizedAccessException or
            ArgumentException;
}
