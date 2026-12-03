# Selection translation MVP

This branch adds the first in-app native selection-capture path to the WinLens-derived application.

## Included

- UI Automation selection capture through `TextPattern.GetSelection()`.
- A new global shortcut: `Ctrl+Shift+Y`.
- Translation through the existing configured translation backend.
- A small always-on-top result window positioned near the selected text when UI Automation supplies geometry.
- Copy source, copy translation, pin/unpin, and close controls.
- Existing full-screen and region OCR flows remain unchanged.

## Known limits

- This first pass uses UI Automation only. If a focused control does not expose a non-empty TextPattern selection, the app reports that no accessible selection was found. Clipboard capture is a follow-up item.
- Selection bounds are optional; some providers return selected text without geometry.
- The new shortcut is currently fixed to Ctrl+Shift+Y. A settings control will make it configurable in a later pass.
- This has not been exercised against every target application. Test Word, Excel, PowerPoint, Obsidian, Typora, VS Code, SumatraPDF, Acrobat, Edge, Chrome, and WeChat on Windows.

## Build

The project targets .NET 10 / Windows 10 2004 or later. Build on Windows with the .NET 10 SDK:

```powershell
dotnet restore
dotnet build -c Release
dotnet test tests/WinLens.Core.Tests/WinLens.Core.Tests.csproj -c Release
```

## GitHub Actions

On a fork, enable Actions in the repository's **Actions** tab before relying on CI. If the pull request was opened while Actions were disabled, enabling workflows may not retroactively start a run for that existing commit; a subsequent push to the pull-request branch will generate a new `pull_request` synchronization event. Check the pull request's **Checks** section and confirm all required jobs pass before merging.
