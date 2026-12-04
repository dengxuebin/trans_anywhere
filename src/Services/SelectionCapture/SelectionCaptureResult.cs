using System;
using System.Windows;

namespace WinLens.Services.SelectionCapture;

/// <summary>
/// Text captured from the currently focused application.
/// Bounds are screen coordinates supplied by UI Automation; they may be null when
/// the provider exposes selected text but no usable range geometry.
/// </summary>
public sealed record SelectionCaptureResult(
    string Text,
    string Source,
    Rect? Bounds,
    int ProcessId,
    string? ControlType,
    DateTimeOffset CapturedAt);
