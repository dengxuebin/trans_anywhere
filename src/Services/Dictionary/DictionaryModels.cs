using System.Collections.Generic;

namespace WinLens.Services.Dictionary;

public sealed record DictionaryEntry(
    string Headword,
    string PartOfSpeech,
    string? Pronunciation,
    string? AudioUrl,
    IReadOnlyList<string> Definitions,
    IReadOnlyList<string> Examples);

public sealed record DictionaryLookupResponse(
    IReadOnlyList<DictionaryEntry> Entries,
    IReadOnlyList<string> Suggestions);
