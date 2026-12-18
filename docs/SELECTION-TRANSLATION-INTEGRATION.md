# Selection translation MVP — integration notes

## Entry point

The tray application registers a third global hotkey, Ctrl+Shift+Y. The handler calls `UiAutomationSelectionCapture.TryCaptureAsync()`. If a supported text selection is found, it passes the selected text to the existing `TranslationService.TranslateAsync()` and opens `SelectionTranslationWindow` near the returned physical-pixel rectangle.

## Fallback behavior

This initial change deliberately does not synthesize Ctrl+C. When UI Automation cannot read a selection, a tray notification tells the user to use the existing region OCR shortcut (Ctrl+Shift+R). The next implementation step is a clipboard adapter with sequence-number safeguards, followed by automatic fallback to OCR.

## Safety and privacy

- No selection text is written to logs.
- No screenshots are taken for the native-selection path.
- The existing translation backend and its configured privacy behavior are reused.
- A translation popup is owned by the current application and is excluded from capture.
- UI Automation calls run off the WPF dispatcher thread and have a bounded wait.
