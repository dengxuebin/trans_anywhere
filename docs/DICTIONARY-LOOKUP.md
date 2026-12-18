# Dictionary lookup

## Using the feature

1. Select an English word or short phrase in an application.
2. Press \`Ctrl+Shift+D\`, or choose **Look up selected word** from the WinLens tray menu.
3. Switch between **韦氏词典**, **韦氏同义**, **开放词典**, and **韦氏官网**.

Dictionary lookup uses the same Windows UI Automation selection reader and clipboard fallback as selection translation.

## Floating actions on text selection

WinLens can show a small action bar next to selected text. When the active application reports a native text-selection change through UI Automation's TextPattern event, WinLens waits briefly for the selection to settle and then offers two actions:

- **Translate selection** — uses the existing selection-translation backend and displays the translation popup.
- **Look up selected word** — opens the existing dictionary popup with the selected word or short phrase.

The action bar carries the text and selection bounds captured from the source application, so the action still works after clicking the bar moves focus away from that application. It does not replace the global shortcuts: applications that do not expose UI Automation TextPattern selection events can continue to use **Ctrl+Shift+Y** and **Ctrl+Shift+D**.

**SumatraPDF fallback:** Sumatra registers its custom UI Automation provider on the PDF canvas HWND through `WM_GETOBJECT` / `UiaReturnRawElementProvider`. WinLens therefore preserves the HWND under the mouse (instead of reducing it to only a process ID), calls `AutomationElement.FromHandle()` on that HWND and its native parents, then walks the exposed UIA tree with `RawViewWalker` to locate the Document TextPattern provider. While SumatraPDF is foreground, WinLens polls the same HWND-rooted provider every 250 ms and waits for two stable selection snapshots before showing the action bar. The mouse-up path prefers copied text when available and restores the previous clipboard. Selection diagnostics (without selected text) are written to `%APPDATA%\WinLens\selection-capture.log` for troubleshooting.

## Merriam-Webster API keys

WinLens supports two separate Merriam-Webster reference APIs:

- **Collegiate Dictionary** — definitions, pronunciations, examples, etymology, usage and synonym paragraphs.
- **Collegiate Thesaurus** — synonyms, near synonyms, related words, synonymous phrases, antonyms and near antonyms.

When registering an application at https://www.dictionaryapi.com/register/index, request both references. Merriam-Webster allows two API keys per developer registration. Paste each key into its matching field under **WinLens Settings → English dictionaries**. The two keys are stored independently and encrypted for the current Windows user with DPAPI.

Do not put both API keys into one field. The dictionary key is sent only to the \`/collegiate/json/\` endpoint; the thesaurus key is sent only to the \`/thesaurus/json/\` endpoint.


## Open Dictionary API

The **开放词典** tab uses the free, keyless Open Dictionary API. WinLens prefers the full v3 endpoint and automatically falls back to the simpler v2 compatibility endpoint if v3 returns source metadata but no usable definition senses:

`https://api.opendictionary.dev/api/v3/entries/en/{word}`

It provides English definitions grouped by part of speech and sense, IPA pronunciations, accent labels, audio links with per-file author / source / license metadata, inflected forms, etymology, examples, and lexical relations. Unknown words return HTTP 404; WinLens checks the status before trying to parse the response body.

The dictionary data comes from Wiktionary, extracted by Wiktextract and published by kaikki.org. The response includes source URLs and the content license (CC BY-SA 4.0); WinLens displays this attribution and links to the source and license. Audio files are from Wikimedia Commons and retain their own author and license metadata.

Responses are cached under `%LocalAppData%\\WinLens\\DictionaryCache\\OpenDictionary-v2`. Only entries with at least one usable definition are cached; metadata-only responses are never cached. Fresh entries are reused for seven days. If the API is unavailable, a cached result up to 30 days old may be shown with an explicit stale-cache label. The cache is capped at 500 entries and contains only dictionary lookup responses.

Fair-use limit: 100 requests per IP address per 10 seconds. The application sets a descriptive User-Agent and caches successful lookups.


## Dictionary content shown

The in-app lookup parses the structured JSON entry rather than displaying only the \`shortdef\` field. When supplied by the Collegiate Dictionary API, the popup displays:

- Separate headword / homograph entries, parts of speech, and entry-section metadata. If the API marks an entry as `geog`, `biog`, `idioms`, or `fw&p`, WinLens labels that entry accordingly.
- Main senses, divided senses, labels, definition text, and verbal illustrations.
- The API's `shortdef` is used only as a compact fallback preview when no full sense tree is returned; it is not shown alongside complete definitions.
- Multiple pronunciations and audio links.
- Variants, alternate headwords, inflected forms, and run-on forms / phrases.
- Supplemental examples and top-level quotations, including author, source, and date attribution when supplied.
- Usage discussions and synonym discussions, including the discussion's `sarefs` links to related synonym sections.
- Entry- and sense-level etymologies, and first-known-use dates. The app labels the Collegiate `et` and `date` material as Word History / Word Origin.
- Cognate / variant cross-references (`cxs`), directional cross-references (`dxnls`), illustration links, and table links.

Several Merriam-Webster webpage modules are not part of the two Collegiate API responses: **Browse Nearby Words** (site navigation), **Rhymes**, **Phrases Containing** (a reverse phrase index), **Recent Examples on the Web** (automatically compiled from external online sources), and **Did you know?** (editorial content). The Collegiate Dictionary's run-on phrases and the Thesaurus API's `phrase_list` are different data: the latter contains phrases synonymous with a particular sense, not the website's reverse phrase index. WinLens links to the official web entry for these website-only modules rather than fabricating or scraping them.

The API's `meta.section` identifies sections such as `alpha`, `biog`, `geog`, `idioms`, and `fw&p`. WinLens surfaces the non-alphabetical section labels when the API returns those entries. Whether a geographical or biographical entry is returned for a particular query is determined by Merriam-Webster's data, not by WinLens.

## Thesaurus content shown

The **韦氏同义** tab calls the official Collegiate Thesaurus API and is the only place where Thesaurus results are displayed; the main **韦氏词典** tab contains only Collegiate Dictionary entries. The Thesaurus view uses **Synonyms of [headword]** as its entry heading, keeps different senses separate, and focuses on synonym / related-word groups rather than repeating the main dictionary entry. When supplied, it displays:

- Part of speech and a brief sense definition to distinguish the meaning to which each synonym group belongs (not the full dictionary entry or usage examples).
- **Synonyms & Similar Words** (\`syn_list\`).
- **Synonyms & Near Synonyms** (\`sim_list\`).
- **Related Words** (\`rel_list\`).
- **Synonymous Phrases** (\`phrase_list\`).
- **Near Antonyms** (\`near_list\`).
- **Antonyms** (\`ant_list\`).
- **Antonyms & Near Antonyms** (\`opp_list\`).
- Word-specific subject / regional / usage labels and spelling variants.
- Cognate / spelling cross-references in the dictionary and "see also" synonym-section links in Synonym Discussions.

These word groups should not be flattened together. Merriam-Webster's online thesaurus presents different senses separately (for example, *alliance* “as in treaty”, “as in coalition”, and “as in partnership”). The app therefore renders separate sections for each sense and preserves the API's group boundaries.

When no exact headword is found, the API may return spelling suggestions. The popup displays those suggestions and provides a link to the corresponding official online entry.

Official product pages and JSON field documentation:

- https://www.dictionaryapi.com/products/api-collegiate-dictionary.htm
- https://www.dictionaryapi.com/products/api-collegiate-thesaurus
- https://www.dictionaryapi.com/products/json

## Usage and attribution

The API terms currently limit non-commercial use to 1,000 queries per day per API key per reference work. Commercial use requires a separate license. Applications using Merriam-Webster APIs must follow the current logo / attribution requirements. Check the current terms and branding guidelines before distributing the app or enabling commercial use:

- https://www.dictionaryapi.com/info/terms-of-service
- https://www.dictionaryapi.com/info/branding-guidelines

## API connection and timeout handling

Dictionary and Thesaurus requests are independent and run in parallel. Each request is allowed up to 30 seconds for the complete response (including the JSON body). A timeout or transient connection failure is retried once with a short delay. A slow Dictionary response does not block the Thesaurus tab.

If a request still times out:

1. Confirm that the computer can access `https://www.dictionaryapi.com` (the API host), not just `www.merriam-webster.com` (the public website).
2. Temporarily check whether a VPN, corporate proxy, firewall, DNS filter, or security product is blocking `dictionaryapi.com`.
3. Verify each API key is in the matching field: Collegiate Dictionary key for the dictionary API and Collegiate Thesaurus key for the thesaurus API.
4. A timeout is a network/response-time problem; an invalid key normally returns an HTTP 401/403 message instead.

The app does not write either key into its logs or expose it in the error text.

## 韦氏官网（Merriam-Webster）

The **韦氏官网** tab uses Microsoft Edge WebView2 to open the official dictionary page for the selected headword directly inside the WinLens popup. It provides back, forward, refresh, an address bar, and an option to open the current page in the default browser. WinLens does not scrape, parse, copy, or archive webpage content.

The browser profile is stored under the current Windows user's Local AppData in `WinLens/WebView2`. The PC needs the Microsoft Edge WebView2 Runtime (the SDK/control library is included by WinLens, but the browser runtime is installed separately). If it is unavailable, the tab shows an initialization error, keeps the external-browser fallback available, and provides a toolbar link to Microsoft's official runtime installer: https://developer.microsoft.com/microsoft-edge/webview2/.

The lookup popup uses an opaque WPF window and the standard HWND-backed WebView2 control. This avoids hosting the browser inside the transparent layered window previously used by the popup, which could cause blank rendering or input/hit-testing problems. The WebView2 control is initialized only when the user selects the **韦氏官网** tab.

Merriam-Webster's terms permit display/print/download only for personal, non-commercial use and prohibit data mining, robots, screen scraping, and similar extraction without express written consent. Do not use the embedded site for commercial distribution or automated content collection; review the current terms before distribution: https://www.merriam-webster.com/terms-of-use. <Cite refs={["turn852336view0"]}/>

## Global hotkey troubleshooting

WinLens is a single-instance tray application. When updating, exit the previous WinLens process from its tray menu before starting the new build. The app now detects an already-running older process and displays a message instead of launching a second copy that would fail to acquire global hotkeys. The tray-menu shortcut hint shows **快捷键未注册** when Windows rejects a registration; the startup notification includes the registration error.

## SumatraPDF selection accuracy

For dictionary lookup in SumatraPDF, WinLens prefers the text copied from the active PDF selection over the UI Automation TextPattern result. The UI Automation value remains a fallback if the copy operation is unavailable. For floating actions, the mouse-up point is first resolved to the PDF Document provider, and clipboard capture is attempted even when UIA returns no selection range. The copy fallback verifies that the foreground process is still SumatraPDF and restores the previous clipboard when safe. Hover over the lookup status line to see whether the query came from Clipboard copy or Windows UI Automation.

## Windows build targets

For now, CI and release workflows publish Windows x64 only. ARM64 build and release jobs are paused.

## Current scope

- Looks up words and short phrases (up to 100 characters).
- Collegiate Dictionary API and Collegiate Thesaurus API use separate user-provided API keys.
- Open Dictionary API is keyless and supplies Wiktionary-based English definitions with CC BY-SA 4.0 attribution.
- The popup renders Merriam-Webster API data and Open Dictionary data as separate sources; it is not a pixel-for-pixel mirror of every module on Merriam-Webster's public website.
- The **韦氏官网** tab offers in-app WebView2 browsing.
- The dictionary hotkey is currently fixed to \`Ctrl+Shift+D\`.
