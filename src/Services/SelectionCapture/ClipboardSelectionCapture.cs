using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace WinLens.Services.SelectionCapture;

/// <summary>
/// Fallback for applications whose UI Automation provider does not expose the
/// active selection. Sends Ctrl+C to the still-focused application, reads plain
/// text, then restores the previous clipboard when no other app has changed it.
/// All Clipboard calls must run on the WPF STA dispatcher thread.
/// </summary>
public sealed class ClipboardSelectionCapture
{
    private const byte VkControl = 0x11;
    private const byte VkShift = 0x10;
    private const byte VkD = 0x44;
    private const byte VkC = 0x43;
    private const byte VkY = 0x59;
    private const uint KeyUp = 0x0002;
    private const short KeyDownMask = unchecked((short)0x8000);

    private readonly int _maxTextLength;
    private readonly int _waitMilliseconds;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    public ClipboardSelectionCapture(int maxTextLength = 24_000, int waitMilliseconds = 900)
    {
        _maxTextLength = Math.Clamp(maxTextLength, 256, 250_000);
        _waitMilliseconds = Math.Clamp(waitMilliseconds, 200, 3_000);
    }

    public async Task<SelectionCaptureResult?> TryCaptureAsync(
        CancellationToken cancellationToken = default,
        int? expectedProcessId = null,
        bool controlAlreadyDown = false)
    {
        // For a sustained Ctrl gesture, Ctrl is intentionally still held. In that
        // case wait only for other modifiers / trigger keys and send C without a
        // second Ctrl-down event. For a normal tap, wait until all Ctrl keys are up.
        if (!await WaitForHotkeyKeysReleased(
                cancellationToken, allowControlDown: controlAlreadyDown).ConfigureAwait(true))
        {
            return null;
        }

        IDataObject? previousClipboard;
        uint sequenceBeforeSnapshot;
        uint sequenceBeforeCopy;

        try
        {
            sequenceBeforeSnapshot = GetClipboardSequenceNumber();
            previousClipboard = Clipboard.GetDataObject();
            sequenceBeforeCopy = GetClipboardSequenceNumber();

            // Do not risk restoring a stale clipboard snapshot if another app
            // changed the clipboard while the snapshot was being taken.
            if (sequenceBeforeCopy != sequenceBeforeSnapshot)
                return null;
        }
        catch (COMException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        var foreground = GetForegroundWindow();
        _ = GetWindowThreadProcessId(foreground, out uint processId);
        if (foreground == IntPtr.Zero || processId == 0 || processId == Environment.ProcessId)
            return null;
        if (expectedProcessId.HasValue &&
            processId != unchecked((uint)expectedProcessId.Value))
            return null;

        string? copiedText = null;
        uint observedSequence = sequenceBeforeCopy;
        bool clipboardChanged = false;

        try
        {
            bool keepPhysicalControlDown = controlAlreadyDown &&
                (GetAsyncKeyState(VkControl) & KeyDownMask) != 0;
            SendCopyShortcut(keepPhysicalControlDown);

            var deadline = DateTime.UtcNow.AddMilliseconds(_waitMilliseconds);
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();

                uint currentSequence = GetClipboardSequenceNumber();
                if (currentSequence != sequenceBeforeCopy)
                {
                    clipboardChanged = true;
                    observedSequence = currentSequence;

                    try
                    {
                        if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                            copiedText = Clipboard.GetText(TextDataFormat.UnicodeText);
                        else if (Clipboard.ContainsText(TextDataFormat.Text))
                            copiedText = Clipboard.GetText(TextDataFormat.Text);
                    }
                    catch (COMException)
                    {
                        // The owning application may still be rendering clipboard data.
                    }
                    catch (InvalidOperationException)
                    {
                        // Retry until the bounded wait expires.
                    }

                    if (!string.IsNullOrWhiteSpace(copiedText))
                        break;
                }

                await Task.Delay(50, cancellationToken).ConfigureAwait(true);
            }
        }
        finally
        {
            // Restore only if the clipboard still contains the data produced by
            // our Ctrl+C. If the user or another app copied something meanwhile,
            // leave that newer clipboard content untouched.
            if (clipboardChanged)
            {
                observedSequence = GetClipboardSequenceNumber();
                TryRestoreClipboard(previousClipboard, observedSequence);
            }
        }

        if (string.IsNullOrWhiteSpace(copiedText))
            return null;

        copiedText = copiedText.Trim();
        if (copiedText.Length > _maxTextLength)
            copiedText = copiedText[.._maxTextLength];

        return new SelectionCaptureResult(
            copiedText,
            "clipboard-copy-selection",
            null,
            unchecked((int)processId),
            null,
            DateTimeOffset.Now);
    }

    private static async Task<bool> WaitForHotkeyKeysReleased(
        CancellationToken cancellationToken, bool allowControlDown)
    {
        const int maxWaitMilliseconds = 900;
        const int pollMilliseconds = 25;
        int elapsed = 0;

        while (elapsed < maxWaitMilliseconds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool controlDown = (GetAsyncKeyState(VkControl) & KeyDownMask) != 0;
            bool shiftDown = (GetAsyncKeyState(VkShift) & KeyDownMask) != 0;
            bool dictionaryKeyDown = (GetAsyncKeyState(VkD) & KeyDownMask) != 0;
            bool selectionKeyDown = (GetAsyncKeyState(VkY) & KeyDownMask) != 0;
            bool controlStateAcceptable = allowControlDown ? controlDown || elapsed > 0 : !controlDown;

            if (controlStateAcceptable && !shiftDown &&
                !dictionaryKeyDown && !selectionKeyDown)
            {
                return true;
            }

            await Task.Delay(pollMilliseconds, cancellationToken).ConfigureAwait(true);
            elapsed += pollMilliseconds;
        }

        return false;
    }

    private static void SendCopyShortcut(bool keepControlDown)
    {
        if (!keepControlDown)
            keybd_event(VkControl, 0, 0, UIntPtr.Zero);

        keybd_event(VkC, 0, 0, UIntPtr.Zero);
        keybd_event(VkC, 0, KeyUp, UIntPtr.Zero);

        if (!keepControlDown)
            keybd_event(VkControl, 0, KeyUp, UIntPtr.Zero);
    }

    private static void TryRestoreClipboard(IDataObject? previousClipboard, uint expectedSequence)
    {
        try
        {
            if (GetClipboardSequenceNumber() != expectedSequence)
                return;

            if (previousClipboard is null)
                Clipboard.Clear();
            else
                Clipboard.SetDataObject(previousClipboard, copy: true);
        }
        catch (COMException)
        {
            // Clipboard restoration is best-effort; never block translation.
        }
        catch (InvalidOperationException)
        {
            // Clipboard may be temporarily locked by another process.
        }
    }
}
