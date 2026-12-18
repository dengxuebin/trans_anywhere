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

public sealed record DictionaryCrossReference(
    string Label,
    string Word,
    string TargetId,
    string? SenseNumber);

public sealed record DictionaryParagraph(
    string Heading,
    string Text,
    IReadOnlyList<string> Examples,
    IReadOnlyList<string> CrossReferences);

public sealed record DictionaryQuote(
    string Text,
    string? Author,
    string? Source,
    string? Date);

public sealed record DictionaryArtwork(
    string Id,
    string? Caption);

public sealed record DictionaryTable(
    string Id,
    string DisplayName);

public sealed record DictionaryEntry(
    string Headword,
    string PartOfSpeech,
    int? Homograph,
    string Section,
    IReadOnlyList<string> Labels,
    IReadOnlyList<DictionaryCrossReference> CognateCrossReferences,
    IReadOnlyList<DictionaryPronunciation> Pronunciations,
    IReadOnlyList<string> QuickDefinitions,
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
    IReadOnlyList<string> CrossReferences,
    IReadOnlyList<DictionaryQuote> Quotes,
    DictionaryArtwork? Artwork,
    IReadOnlyList<DictionaryTable> Tables);

public sealed record DictionaryLookupResponse(
    IReadOnlyList<DictionaryEntry> Entries,
    IReadOnlyList<string> Suggestions);

public sealed record ThesaurusWord(
    string Word,
    IReadOnlyList<string> Labels,
    IReadOnlyList<string> Variants);

public sealed record ThesaurusWordGroup(
    IReadOnlyList<ThesaurusWord> Words);

public sealed record ThesaurusSense(
    string Number,
    string? Divider,
    string Definition,
    IReadOnlyList<string> Examples,
    IReadOnlyList<ThesaurusWordGroup> Synonyms,
    IReadOnlyList<ThesaurusWordGroup> SimilarWords,
    IReadOnlyList<ThesaurusWordGroup> RelatedWords,
    IReadOnlyList<ThesaurusWordGroup> Phrases,
    IReadOnlyList<ThesaurusWordGroup> NearAntonyms,
    IReadOnlyList<ThesaurusWordGroup> Antonyms,
    IReadOnlyList<ThesaurusWordGroup> Opposites,
    IReadOnlyList<string> SynonymCrossReferences,
    IReadOnlyList<ThesaurusSense> SubSenses);

public sealed record ThesaurusEntry(
    string Headword,
    string PartOfSpeech,
    IReadOnlyList<ThesaurusSense> Senses,
    IReadOnlyList<string> AllSynonyms,
    IReadOnlyList<string> AllAntonyms);

public sealed record ThesaurusLookupResponse(
    IReadOnlyList<ThesaurusEntry> Entries,
    IReadOnlyList<string> Suggestions);
