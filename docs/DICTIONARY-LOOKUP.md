# Dictionary lookup

## Using the feature

1. Select an English word or short phrase in an application.
2. Press `Ctrl+Shift+D`, or choose **Look up selected word** from the WinLens tray menu.
3. Switch between the **Merriam-Webster** and **Longman** tabs.

Dictionary lookup uses the same Windows UI Automation selection reader and clipboard fallback as selection translation.

## Merriam-Webster

The in-app lookup uses Merriam-Webster's official Collegiate Dictionary API.

1. Open https://www.dictionaryapi.com/register/index.
2. Register an application and request the **Collegiate Dictionary** API key.
3. Verify the registration email and retrieve the key from the developer account.
4. Open WinLens Settings → English dictionaries and paste the key into **Merriam-Webster API key**.
5. Select a word and press `Ctrl+Shift+D`.

The key is stored encrypted for the current Windows user with Windows DPAPI. It is not written to logs.

Merriam-Webster's terms currently permit non-commercial use up to 1,000 queries per day per reference work; commercial use requires a separate license. The application displays the official, unmodified Merriam-Webster logo and identifies the API product. Check the current API Terms and Branding Guidelines before distributing the application or enabling commercial use:

- https://www.dictionaryapi.com/info/terms-of-service
- https://www.dictionaryapi.com/info/branding-guidelines
- https://www.dictionaryapi.com/products/api-collegiate-dictionary.htm

## Longman

The Longman tab opens the selected headword in Pearson's official Longman Dictionary of Contemporary English online service:

https://www.ldoceonline.com

This version does not scrape or copy Longman dictionary text into WinLens. Pearson's terms restrict automated extraction of content, and no public third-party Longman dictionary API was identified in the developer materials reviewed for this implementation. Displaying Longman definitions directly inside WinLens requires a Pearson-authorized data feed or written permission.

## Current scope

- Looks up words and short phrases (up to 100 characters).
- Merriam-Webster: headword, part of speech, pronunciation respelling, audio link, concise definitions, and examples when the API returns them.
- Longman: opens the matching official online entry in the default browser.
- The dictionary hotkey is currently fixed to `Ctrl+Shift+D`.
