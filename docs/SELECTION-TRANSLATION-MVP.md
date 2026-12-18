# Selection translation MVP

This branch adds the first native text-selection translation path to the WinLens-derived application.

## Included

- UI Automation selection capture through `TextPattern.GetSelection()`.
- Searches both the focused element / its ancestors and text-provider descendants, including PDF-reader Document elements such as SumatraPDF's.
- Clipboard-copy fallback for applications that do not expose a usable UI Automation selection.
- The clipboard fallback waits for the selection shortcut modifiers to be released, sends `Ctrl+C`, reads plain text, and best-effort restores the previous clipboard if no other app has changed it in the meantime.
- A new global shortcut: `Ctrl+Shift+Y`.
- Translation through the existing configured translation backend.
- A small always-on-top result window positioned near the selected text when UI Automation supplies geometry.
- A compact floating action bar that appears after a standalone Ctrl gesture:
  - Select text, then tap Ctrl; or press and hold Ctrl. A sustained press is recognized after about 220 ms.
  - For browsers and other UIA providers, WinLens reuses a fresh UIA selection snapshot when available. Otherwise it tries clipboard copy, then UI Automation.
  - For SumatraPDF, whose custom Document provider may not expose a usable text selection, a sustained Ctrl press sends only the **C** key while Ctrl remains physically held; this lets the clipboard fallback capture the selection before Ctrl is released.
  - **paragraphs** translates the captured selection.
  - **words** opens dictionary lookup for the captured selection.
  - The Ctrl hook observes the key without consuming it or registering Ctrl as a system-wide hotkey. Ctrl combinations such as Ctrl+C and Ctrl+Shift+Y are ignored.
  - Releasing Ctrl after a long-press reveal does not immediately repeat the same capture.
- A restyled dark tray menu with grouped actions and a reminder to tap Ctrl after selecting text.
- Copy source, copy translation, pin/unpin, and close controls.
- Existing full-screen and region OCR flows remain unchanged.

## Known limits

- Clipboard fallback depends on the target application supporting `Ctrl+C` for its current selection. If neither UI Automation nor clipboard copying can retrieve text, use the existing region OCR shortcut (`Ctrl+Shift+R`).
- Clipboard restoration is best-effort. If another app changes the clipboard after the copy operation, the newer clipboard contents are left untouched.
- Ctrl+Shift+Y remains available as a direct keyboard fallback. The floating action bar requires a standalone Ctrl gesture and does not appear for ordinary text selections.
- If the low-level Ctrl observer cannot start, the direct Ctrl trigger is unavailable; Ctrl+Shift+Y and Ctrl+Shift+D remain available.
- The popup placement and UI Automation behavior still need manual Windows tests in Word, Excel, PowerPoint, Obsidian, Typora, VS Code, SumatraPDF, Acrobat, Edge, Chrome and chat apps.

## Build

The project targets .NET 10 / Windows 10 2004 or later. Build on Windows with the .NET 10 SDK:

```powershell
dotnet restore
dotnet build -c Release
dotnet test tests/WinLens.Core.Tests/WinLens.Core.Tests.csproj -c Release
```

## GitHub Actions

The `build` workflow runs unit tests and builds / publishes Windows x64 and ARM64 packages. Confirm all jobs pass and test the new shortcut in the target Windows applications before merging.


### System tray stability

- The app uses the Windows Forms `NotifyIcon` and native `ContextMenuStrip` for the notification-area icon and menu. The prior `Hardcodet.NotifyIcon.Wpf` dependency was removed because its DPI helper creates an extra WPF `HwndSource`, and its tray context menu creates a WPF `Popup`; both paths appeared in user crash logs during native window creation.
