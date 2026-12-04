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
/// Captures an existing text selection through Microsoft UI Automation.
/// Some applications (including SumatraPDF) expose their text provider on a
/// child Document element rather than on the focused canvas element.
/// </summary>
public sealed class UiAutomationSelectionCapture
{
    private readonly TimeSpan _timeout;
    private readonly int _maxParentDepth;
    private readonly int _maxTextLength;

    private static readonly System.Windows.Automation.Condition DocumentCondition =
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document);

    private static readonly System.Windows.Automation.Condition TextPatternAvailableCondition =
        new PropertyCondition(AutomationElement.IsTextPatternAvailableProperty, true);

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
    /// Reads a non-empty selection from the focused control, its ancestors, or
    /// a text-provider descendant of those elements. A timeout or unsupported
    /// control returns null so another capture provider can run.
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

    /// <summary>
    /// Reads the selection from the specific TextPattern provider that raised a
    /// TextSelectionChanged event. This avoids relying on whichever control happens
    /// to be focused after the user finishes dragging a selection.
    /// </summary>
    public async Task<SelectionCaptureResult?> TryCaptureFromElementAsync(
        AutomationElement element,
        CancellationToken cancellationToken = default)
    {
        if (element is null)
            return null;

        var work = Task.Run(() =>
        {
            try
            {
                int processId = element.Current.ProcessId;
                if (processId == Environment.ProcessId)
                    return null;

                return TryReadTextSelection(element, processId);
            }
            catch (Exception ex) when (IsRecoverableAutomationException(ex))
            {
                return null;
            }
        }, CancellationToken.None);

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

    /// <summary>
    /// Resolves the UI Automation element under a screen point and walks back to
    /// the PDF Document text provider. This is more reliable for SumatraPDF than
    /// querying only FocusedElement after a mouse selection.
    /// </summary>
    public async Task<(bool IsDocument, SelectionCaptureResult? Selection)> TryCaptureAtPointAsync(
        Point screenPoint,
        int expectedProcessId,
        CancellationToken cancellationToken = default)
    {
        var work = Task.Run(() =>
        {
            try
            {
                AutomationElement target = AutomationElement.FromPoint(screenPoint);
                int processId = target.Current.ProcessId;
                if (processId != expectedProcessId || processId == Environment.ProcessId)
                    return (false, (SelectionCaptureResult?)null);

                AutomationElement? current = target;
                for (int depth = 0; current is not null && depth < _maxParentDepth; depth++)
                {
                    if (current.Current.ProcessId != processId)
                        break;

                    bool isDocument = current.Current.ControlType == ControlType.Document;
                    bool hasTextPattern = current.TryGetCurrentPattern(
                        TextPattern.Pattern, out _);

                    if (isDocument || hasTextPattern)
                    {
                        var selected = TryReadTextSelection(current, processId);
                        if (selected is not null || isDocument)
                            return (true, selected);
                    }

                    // Sumatra's PageProvider is a raw UIA fragment child of Document.
                    // ControlViewWalker may skip custom fragment nodes; RawViewWalker
                    // preserves the exact Page -> Document parent relationship.
                    current = GetRawParent(current);
                }

                // Some fragment providers expose the document as a child of the
                // canvas rather than as a normal Control View ancestor.
                AutomationElement? provider =
                    target.FindFirst(TreeScope.Descendants, DocumentCondition);
                provider ??= target.FindFirst(TreeScope.Descendants, TextPatternAvailableCondition);

                if (provider is not null && provider.Current.ProcessId == processId)
                    return (true, TryReadTextSelection(provider, processId));

                return (false, (SelectionCaptureResult?)null);
            }
            catch (Exception ex) when (IsRecoverableAutomationException(ex))
            {
                return (false, (SelectionCaptureResult?)null);
            }
        }, CancellationToken.None);

        try
        {
            return await work.WaitAsync(_timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return (false, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsRecoverableAutomationException(ex))
        {
            return (false, null);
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

            // Several providers put the actual text container below the focused
            // canvas/control. SumatraPDF's tree is Canvas -> Document (TextPattern).
            selected = TryReadTextProviderDescendant(current, processId);
            if (selected is not null)
                return selected;

            current = GetControlParent(current);
        }

        return null;
    }

    private SelectionCaptureResult? TryReadTextProviderDescendant(
        AutomationElement root,
        int processId)
    {
        try
        {
            // Prefer a document provider (typical for PDF readers), then any
            // descendant that advertises TextPattern.
            AutomationElement? provider = root.FindFirst(TreeScope.Descendants, DocumentCondition);
            provider ??= root.FindFirst(TreeScope.Descendants, TextPatternAvailableCondition);

            return provider is null ? null : TryReadTextSelection(provider, processId);
        }
        catch (Exception ex) when (IsRecoverableAutomationException(ex))
        {
            return null;
        }
    }

    private SelectionCaptureResult? TryReadTextSelection(
        AutomationElement element,
        int processId)
    {
        try
        {
            // Descendant searches must not accidentally consume a provider hosted by
            // another process (for example, an embedded accessibility surface).
            if (element.Current.ProcessId != processId)
                return null;

            if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var patternObject) ||
                patternObject is not TextPattern textPattern)
            {
                return null;
            }

            if (textPattern.SupportedTextSelection == SupportedTextSelection.None)
                return null;

            TextPatternRange[] ranges = textPattern.GetSelection();
            if (ranges is null || ranges.Length == 0)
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
            Rect[] rectangles = range.GetBoundingRectangles();
            Rect? bounds = null;

            foreach (Rect rect in rectangles)
            {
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

    private static AutomationElement? GetRawParent(AutomationElement element)
    {
        try
        {
            return TreeWalker.RawViewWalker.GetParent(element);
        }
        catch (Exception ex) when (IsRecoverableAutomationException(ex))
        {
            return null;
        }
    }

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
