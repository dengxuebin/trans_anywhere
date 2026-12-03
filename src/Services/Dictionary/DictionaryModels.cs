using System.Collections.Generic;

namespace WinLens.Services.Dictionary;

public sealed record DictionaryPronunciation(
    string Respelling,
    string? AudioUrl,
    string? Label);

public sealed record DictionarySense(
    string Number,
    string? Divider,
    string Definition,
    IReadOnlyList<string> Labels,
    IReadOnlyList<string> Examples,
    IReadOnlyList<string> UsageNotes,
    string? Etymology,
    IReadOnlyList<DictionarySense> SubSenses);

public sealed record DictionaryWordForm(
    string Word,
    string? Label);

public sealed record DictionaryPhrase(
    string Phrase,
    string PartOfSpeech,
    IReadOnlyList<DictionarySense> Senses);

public sealed record DictionaryParagraph(
    string Heading,
    string Text,
    IReadOnlyList<string> Examples);

public sealed record DictionaryEntry(
    string Headword,
    string PartOfSpeech,
    int? Homograph,
    IReadOnlyList<string> Labels,
    IReadOnlyList<DictionaryPronunciation> Pronunciations,
    IReadOnlyList<DictionarySense> Senses,
    IReadOnlyList<DictionaryWordForm> Variants,
    IReadOnlyList<DictionaryWordForm> Inflections,
    IReadOnlyList<string> Stems,
    IReadOnlyList<DictionaryWordForm> RelatedForms,
    IReadOnlyList<DictionaryPhrase> Phrases,
    string? Etymology,
    string? FirstKnownUse,
    IReadOnlyList<string> SupplementalExamples,
    IReadOnlyList<DictionaryParagraph> UsageNotes,
    IReadOnlyList<DictionaryParagraph> SynonymNotes,
    IReadOnlyList<string> CrossReferences);

public sealed record DictionaryLookupResponse(
    IReadOnlyList<DictionaryEntry> Entries,
    IReadOnlyList<string> Suggestions);
