# Dictionary lookup

## Using the feature

1. Select an English word or short phrase in an application.
2. Press \`Ctrl+Shift+D\`, or choose **Look up selected word** from the WinLens tray menu.
3. Switch between the **Merriam-Webster** and **Longman** tabs.

Dictionary lookup uses the same Windows UI Automation selection reader and clipboard fallback as selection translation.

## Merriam-Webster

The in-app lookup uses Merriam-Webster's official Collegiate Dictionary API.

1. Open https://www.dictionaryapi.com/register/index.
2. Register an application and request the **Collegiate Dictionary** API key.
3. Verify the registration email and retrieve the key from the developer account.
4. Open WinLens Settings → English dictionaries and paste the key into **Merriam-Webster API key**.
5. Select a word and press \`Ctrl+Shift+D\`.

The key is stored encrypted for the current Windows user with Windows DPAPI. It is not written to logs.

### What is displayed

WinLens parses the structured JSON entry rather than displaying only the \`shortdef\` field. Merriam-Webster documents \`shortdef\` as an abridged preview of the first three senses, not as a replacement for the complete entry.

When the API provides the data, the popup displays:

- All parsed main senses and divided/sub-senses, with sense numbers and grammatical / subject / usage labels.
- Definitions, sense-level examples, and usage notes embedded in definitions.
- Multiple pronunciation respellings and the associated audio links.
- Spelling variants, alternate headwords, inflected forms, and undefined run-on forms.
- Defined run-on phrases and phrasal expressions with their definitions.
- Supplemental examples, larger usage discussions, and synonym discussion paragraphs.
- Entry-level and sense-level etymologies, first-known-use dates, and cross-references.
- Spelling suggestions when the API returns suggestions instead of a matching entry.

The API schema contains more specialised elements than a compact popup can meaningfully display. Some cross-reference links, tables, illustrations, quotation attributions, and fine-grained typography are not yet rendered as interactive rich content. Therefore the in-app presentation is more complete than the previous short-definition view, but it is not intended to be a pixel-for-pixel replica of Merriam-Webster's website. The website may also surface other reference products or page modules that are not part of the Collegiate Dictionary endpoint.

Official documentation:

- https://www.dictionaryapi.com/products/api-collegiate-dictionary.htm
- https://dictionaryapi.com/products/json

### Terms and attribution

Merriam-Webster's terms permit non-commercial use up to 1,000 queries per day per reference work; commercial use requires a separate license. The application displays the official, unmodified Merriam-Webster logo and identifies the API product. Check the current API Terms and Branding Guidelines before distributing the application or enabling commercial use:

- https://www.dictionaryapi.com/info/terms-of-service
- https://www.dictionaryapi.com/info/branding-guidelines

## Longman

The Longman tab opens the selected headword in Pearson's official Longman Dictionary of Contemporary English online service:

https://www.ldoceonline.com

This version does not scrape or copy Longman dictionary text into WinLens. Displaying Longman definitions directly inside WinLens requires a Pearson-authorized data feed or written permission.

## Current scope

- Looks up words and short phrases (up to 100 characters).
- Merriam-Webster: parses complete structured Collegiate entries and renders the available senses, examples, labels, forms, phrases, usage / synonym discussions, etymology, and other available reference sections.
- Longman: opens the matching official online entry in the default browser.
- The dictionary hotkey is currently fixed to \`Ctrl+Shift+D\`.
