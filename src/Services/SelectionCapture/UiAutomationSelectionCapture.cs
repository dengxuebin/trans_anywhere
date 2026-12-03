using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace WinLens.Services.SelectionCapture;

/// <summary>
/// Captures an existing text selection from the focused Windows application through
/// Microsoft UI Automation. This provider does not simulate Ctrl+C and does not change
/// the clipboard.
/// </summary>
public sealed class UiAutomationSelectionCapture
{
    private readonly TimeSpan _timeout;
    private readonly int _maxParentDepth;
    private readonly int _maxTextLength;

    public UiAutomationSelectionCapture(
        TimeSpan? timeout = null,
        int maxParentDepth = 10,
        int maxTextLength = 24_000)
    {
        _timeout = timeout ?? TimeSpan.FromMilliseconds(1_500);
        _maxParentDepth = Math.Clamp(maxParentDepth, 1, 32);
        _maxTextLength = Math.Clamp(maxTextLength, 256, 250_000);
    }

    /// <summary>
    /// Reads a non-empty selection from the focused control or one of its ancestors.
    /// A timeout or unsupported control returns null so another capture provider can run.
    /// </summary>
    public async Task<SelectionCaptureResult?> TryCaptureAsync(
        CancellationToken cancellationToken = default)
    {
        // UI Automation providers run out-of-process and can be slow or unresponsive.
        // Do not execute their COM calls on the WPF dispatcher thread.
        var work = Task.Run(TryCaptureCore, CancellationToken.None);

        try
        {
            return await work.WaitAsync(_timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsRecoverableAutomationException(ex))
        {
            return null;
        }
    }

    private SelectionCaptureResult? TryCaptureCore()
    {
        AutomationElement? focused;
        try
        {
            focused = AutomationElement.FocusedElement;
        }
        catch (Exception ex) when (IsRecoverableAutomationException(ex))
        {
            return null;
        }

        if (focused is null)
            return null;

        int processId;
        try
        {
            processId = focused.Current.ProcessId;
            // The global shortcut belongs to this app. Do not capture its own settings
            // or translation window.
            if (processId == Environment.ProcessId)
                return null;
        }
        catch (Exception ex) when (IsRecoverableAutomationException(ex))
        {
            return null;
        }

        AutomationElement? current = focused;
        for (int depth = 0; current is not null && depth < _maxParentDepth; depth++)
        {
            var selected = TryReadTextSelection(current, processId);
            if (selected is not null)
                return selected;

            current = GetControlParent(current);
        }

        return null;
    }

    private SelectionCaptureResult? TryReadTextSelection(
        AutomationElement element,
        int processId)
    {
        try
        {
            if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var patternObject) ||
                patternObject is not TextPattern textPattern)
            {
                return null;
            }

            if (textPattern.SupportedTextSelection == SupportedTextSelection.None)
                return null;

            TextPatternRange[] ranges = textPattern.GetSelection();
            if (ranges.Length == 0)
                return null;

            var textParts = new List<string>(ranges.Length);
            Rect? combinedBounds = null;
            int remaining = _maxTextLength;

            foreach (TextPatternRange range in ranges)
            {
                if (remaining <= 0)
                    break;

                string text = range.GetText(remaining);
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                textParts.Add(text);
                remaining -= text.Length;
                combinedBounds = Union(combinedBounds, ReadRangeBounds(range));
            }

            if (textParts.Count == 0)
                return null;

            string capturedText = string.Join(Environment.NewLine, textParts).Trim();
            if (capturedText.Length == 0)
                return null;

            return new SelectionCaptureResult(
                capturedText,
                "uia-text-selection",
                combinedBounds,
                processId,
                SafeControlTypeName(element),
                DateTimeOffset.Now);
        }
        catch (Exception ex) when (IsRecoverableAutomationException(ex))
        {
            return null;
        }
    }

    private static Rect? ReadRangeBounds(TextPatternRange range)
    {
        try
        {
            // UIA returns a flat array of x, y, width, height tuples (not Rect[]).
            double[] rectangles = range.GetBoundingRectangles();
            Rect? bounds = null;

            for (int i = 0; i + 3 < rectangles.Length; i += 4)
            {
                var rect = new Rect(
                    rectangles[i],
                    rectangles[i + 1],
                    rectangles[i + 2],
                    rectangles[i + 3]);
                if (!IsUsable(rect))
                    continue;

                bounds = Union(bounds, rect);
            }

            return bounds;
        }
        catch (Exception ex) when (IsRecoverableAutomationException(ex))
        {
            return null;
        }
    }

    private static Rect? Union(Rect? current, Rect? next)
    {
        if (next is null || !IsUsable(next.Value))
            return current;
        if (current is null || !IsUsable(current.Value))
            return next;

        return Rect.Union(current.Value, next.Value);
    }

    private static bool IsUsable(Rect rect) =>
        !rect.IsEmpty &&
        double.IsFinite(rect.X) &&
        double.IsFinite(rect.Y) &&
        double.IsFinite(rect.Width) &&
        double.IsFinite(rect.Height) &&
        rect.Width > 0 &&
        rect.Height > 0;

    private static AutomationElement? GetControlParent(AutomationElement element)
    {
        try
        {
            return TreeWalker.ControlViewWalker.GetParent(element);
        }
        catch (Exception ex) when (IsRecoverableAutomationException(ex))
        {
            return null;
        }
    }

    private static string? SafeControlTypeName(AutomationElement element)
    {
        try
        {
            return element.Current.ControlType?.ProgrammaticName;
        }
        catch (Exception ex) when (IsRecoverableAutomationException(ex))
        {
            return null;
        }
    }

    private static bool IsRecoverableAutomationException(Exception ex) =>
        ex is ElementNotAvailableException or
            InvalidOperationException or
            COMException or
            UnauthorizedAccessException or
            ArgumentException;
}
