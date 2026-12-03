using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WinLens.Services.Dictionary;

/// <summary>
/// Client for Merriam-Webster's official Collegiate Dictionary API.
/// Parses the structured sense tree and entry-level reference sections rather
/// than using shortdef as though it were the complete dictionary entry.
/// </summary>
public sealed class MerriamWebsterDictionaryProvider
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private const string ApiRoot = "https://www.dictionaryapi.com/api/v3/references/collegiate/json/";

    public async Task<DictionaryLookupResponse> LookupAsync(
        string word,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        word = NormalizeQuery(word);
        apiKey = apiKey?.Trim() ?? "";

        if (word.Length == 0)
            throw new ArgumentException("Enter a word to look up.", nameof(word));
        if (apiKey.Length == 0)
            throw new InvalidOperationException("Add your Merriam-Webster API key in WinLens Settings first.");

        var url = ApiRoot + Uri.EscapeDataString(word) + "?key=" + Uri.EscapeDataString(apiKey);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("WinLens/1.0 (dictionary lookup)");

        using var response = await Http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var message = response.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                    "Merriam-Webster rejected the API key. Check that you requested the Collegiate Dictionary key.",
                System.Net.HttpStatusCode.TooManyRequests =>
                    "The Merriam-Webster API query limit may have been reached. Try again later.",
                _ => $"Merriam-Webster returned HTTP {(int)response.StatusCode}."
            };
            throw new InvalidOperationException(message);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(
            stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return ParseResponse(document.RootElement);
    }

    private static string NormalizeQuery(string? value)
    {
        value = (value ?? "").Trim();
        if (value.Length > 100)
            throw new ArgumentException("Select a word or a short phrase (up to 100 characters).");
        if (value.Any(char.IsControl))
            throw new ArgumentException("The selected text contains line breaks or control characters.");
        return Regex.Replace(value, @"\s+", " ");
    }

    private static DictionaryLookupResponse ParseResponse(JsonElement root)
    {
        var entries = new List<DictionaryEntry>();
        var suggestions = new List<string>();

        if (root.ValueKind != JsonValueKind.Array)
            return new DictionaryLookupResponse(entries, suggestions);

        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var candidate = item.GetString();
                if (!string.IsNullOrWhiteSpace(candidate) && suggestions.Count < 16)
                    suggestions.Add(candidate);
                continue;
            }

            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var headword = CleanHeadword(
                ReadPathString(item, "hwi", "hw") ??
                ReadPathString(item, "meta", "id") ??
                "Entry");

            var hwi = TryGetProperty(item, "hwi", out var headwordInfo) ? headwordInfo : default;
            var labels = MergeDistinct(ReadLabels(item), ReadLabels(hwi));
            var homograph = ReadInt(item, "hom");
            var entrySection = ReadPathString(item, "meta", "section") ?? "";
            var pronunciations = ParsePronunciations(hwi);
            var quickDefinitions = ReadStringArray(item, "shortdef")
                .Select(CleanMarkup)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .ToList();

            var senses = ParseDefinitionSections(item);
            var variants = ParseVariants(item);
            var inflections = ParseInflections(item);
            var stems = ReadStringArrayPath(item, "meta", "stems");
            var relatedForms = ParseUndefinedRunOns(item);
            var phrases = ParseDefinedRunOns(item);
            var etymology = ParseEtymology(item);
            var firstKnownUse = CleanMarkup(ReadString(item, "date") ?? "");
            if (string.IsNullOrWhiteSpace(firstKnownUse))
                firstKnownUse = null;

            var supplementalExamples = ParseSupplementalExamples(item);
            var usageNotes = ParseParagraphs(item, "usages");
            var synonymNotes = ParseParagraphs(item, "syns");
            var cognateCrossReferences = ParseCognateCrossReferences(item);
            var crossReferences = ParseCrossReferences(item);
            var quotes = ParseQuotes(item);
            var artwork = ParseArtwork(item);
            var tables = ParseTables(item);

            // A valid entry may be a short cross-reference without a definition.
            // Keep it when it still has useful headword, inflection or reference data.
            if (senses.Count == 0 &&
                quickDefinitions.Count == 0 &&
                string.IsNullOrWhiteSpace(etymology) &&
                variants.Count == 0 &&
                inflections.Count == 0 &&
                relatedForms.Count == 0 &&
                phrases.Count == 0 &&
                usageNotes.Count == 0 &&
                synonymNotes.Count == 0 &&
                cognateCrossReferences.Count == 0 &&
                quotes.Count == 0 &&
                artwork is null &&
                tables.Count == 0)
            {
                continue;
            }

            entries.Add(new DictionaryEntry(
                headword,
                ReadString(item, "fl") ?? "",
                homograph,
                entrySection,
                labels,
                cognateCrossReferences,
                pronunciations,
                quickDefinitions,
                senses,
                variants,
                inflections,
                stems,
                relatedForms,
                phrases,
                etymology,
                firstKnownUse,
                supplementalExamples,
                usageNotes,
                synonymNotes,
                crossReferences,
                quotes,
                artwork,
                tables));

            // A word can have several homographs and parts of speech. Preserve
            // them all, with a generous guard against malformed or excessive data.
            if (entries.Count >= 20)
                break;
        }

        return new DictionaryLookupResponse(entries, suggestions);
    }

    private static List<DictionarySense> ParseDefinitionSections(JsonElement entry)
    {
        var result = new List<DictionarySense>();
        if (!TryGetProperty(entry, "def", out var definitions) ||
            definitions.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var section in definitions.EnumerateArray())
        {
            if (section.ValueKind != JsonValueKind.Object ||
                !TryGetProperty(section, "sseq", out var sequence))
                continue;

            var inheritedLabels = ReadLabels(section);
            var divider = ReadString(section, "vd");
            CollectSenseTokens(sequence, result, inheritedLabels, divider);
        }

        return result;
    }

    private static void CollectSenseTokens(
        JsonElement node,
        List<DictionarySense> output,
        IReadOnlyList<string> inheritedLabels,
        string? divider)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            if (node.GetArrayLength() >= 2 &&
                node[0].ValueKind == JsonValueKind.String)
            {
                var tag = node[0].GetString();
                var value = node[1];

                if (tag is "sense" or "sen")
                {
                    if (value.ValueKind == JsonValueKind.Object)
                        output.Add(ParseSense(value, inheritedLabels, divider));
                    return;
                }

                if (tag == "bs")
                {
                    if (TryGetProperty(value, "sense", out var bindingSense) &&
                        bindingSense.ValueKind == JsonValueKind.Object)
                        output.Add(ParseSense(bindingSense, inheritedLabels, divider));
                    else
                        CollectSenseTokens(value, output, inheritedLabels, divider);
                    return;
                }

                if (tag == "pseq")
                {
                    CollectSenseTokens(value, output, inheritedLabels, divider);
                    return;
                }
            }

            foreach (var child in node.EnumerateArray())
                CollectSenseTokens(child, output, inheritedLabels, divider);
        }
        else if (node.ValueKind == JsonValueKind.Object)
        {
            if (TryGetProperty(node, "sense", out var sense) && sense.ValueKind == JsonValueKind.Object)
            {
                output.Add(ParseSense(sense, inheritedLabels, divider));
                return;
            }

            foreach (var property in node.EnumerateObject())
                CollectSenseTokens(property.Value, output, inheritedLabels, divider);
        }
    }

    private static DictionarySense ParseSense(
        JsonElement sense,
        IReadOnlyList<string> inheritedLabels,
        string? divider)
    {
        var labels = MergeDistinct(inheritedLabels, ReadLabels(sense));
        var examples = new List<string>();
        var usageNotes = new List<string>();
        var definition = TryGetProperty(sense, "dt", out var definingText)
            ? ReadDataText(definingText, examples, usageNotes)
            : "";

        var subSenses = new List<DictionarySense>();
        if (TryGetProperty(sense, "sdsense", out var dividedSense) &&
            dividedSense.ValueKind == JsonValueKind.Object)
        {
            var subDivider = ReadString(dividedSense, "sd");
            subSenses.Add(ParseSense(dividedSense, labels, subDivider));
        }

        // Some entries include a sense-specific etymology or variant. Show the
        // sense labels and definition here; entry-wide data is rendered below.
        return new DictionarySense(
            ReadString(sense, "sn") ?? "",
            divider,
            definition,
            labels,
            Distinct(examples),
            Distinct(usageNotes),
            ParseEtymology(sense),
            subSenses);
    }

    private static string ReadDataText(
        JsonElement tokens,
        List<string>? examples = null,
        List<string>? usageNotes = null)
    {
        var text = new StringBuilder();
        CollectDataTokens(tokens, text, examples, usageNotes);
        return NormalizeSpaces(text.ToString());
    }

    private static void CollectDataTokens(
        JsonElement node,
        StringBuilder text,
        List<string>? examples,
        List<string>? usageNotes)
    {
        if (node.ValueKind != JsonValueKind.Array)
            return;

        if (node.GetArrayLength() >= 2 && node[0].ValueKind == JsonValueKind.String)
        {
            var tag = node[0].GetString();
            var value = node[1];

            if ((tag is "text" or "t") && value.ValueKind == JsonValueKind.String)
            {
                text.Append(' ').Append(CleanMarkup(value.GetString() ?? ""));
                return;
            }

            if (tag == "vis")
            {
                if (examples != null)
                    AddVisibleExamples(value, examples);
                return;
            }

            if (tag == "uns")
            {
                if (usageNotes != null)
                    AddUsageNotes(value, usageNotes);
                else
                {
                    var ignored = new List<string>();
                    AddUsageNotes(value, ignored);
                }
                return;
            }

            // Notes and run-in structures can contain meaningful text and
            // examples; recursively read their text instead of dropping them.
            CollectDataTokens(value, text, examples, usageNotes);
            return;
        }

        foreach (var child in node.EnumerateArray())
            CollectDataTokens(child, text, examples, usageNotes);
    }

    private static void AddUsageNotes(JsonElement node, List<string> output)
    {
        var text = new StringBuilder();
        var examples = new List<string>();
        CollectDataTokens(node, text, examples, null);
        var note = NormalizeSpaces(text.ToString());
        if (!string.IsNullOrWhiteSpace(note))
            output.Add(note);
        output.AddRange(examples);
    }

    private static void AddVisibleExamples(JsonElement node, List<string> output)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var example in node.EnumerateArray())
            {
                if (example.ValueKind == JsonValueKind.Object)
                {
                    var value = ReadString(example, "t");
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        var cleaned = CleanMarkup(value);
                        if (!string.IsNullOrWhiteSpace(cleaned))
                            output.Add(cleaned);
                    }
                }
            }
        }
    }

    private static List<DictionaryPronunciation> ParsePronunciations(JsonElement hwi)
    {
        var result = new List<DictionaryPronunciation>();
        if (!TryGetProperty(hwi, "prs", out var pronunciations) ||
            pronunciations.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var item in pronunciations.EnumerateArray())
        {
            var respelling = ReadString(item, "mw");
            string? audioUrl = null;
            if (TryGetProperty(item, "sound", out var sound))
                audioUrl = BuildAudioUrl(ReadString(sound, "audio"));

            var label = ReadString(item, "pr");
            if (!string.IsNullOrWhiteSpace(respelling) || !string.IsNullOrWhiteSpace(audioUrl))
                result.Add(new DictionaryPronunciation(respelling ?? "", audioUrl, label));
        }

        return result;
    }

    private static List<DictionaryWordForm> ParseVariants(JsonElement entry)
    {
        var result = new List<DictionaryWordForm>();

        if (TryGetProperty(entry, "vrs", out var variants) &&
            variants.ValueKind == JsonValueKind.Array)
        {
            foreach (var variant in variants.EnumerateArray())
            {
                var word = CleanHeadword(ReadString(variant, "va") ?? "");
                if (!string.IsNullOrWhiteSpace(word))
                    result.Add(new DictionaryWordForm(word, ReadString(variant, "vl")));
            }
        }

        if (TryGetProperty(entry, "ahws", out var alternateHeadwords) &&
            alternateHeadwords.ValueKind == JsonValueKind.Array)
        {
            foreach (var alternate in alternateHeadwords.EnumerateArray())
            {
                var word = CleanHeadword(ReadString(alternate, "hw") ?? "");
                if (!string.IsNullOrWhiteSpace(word))
                    result.Add(new DictionaryWordForm(word, ReadString(alternate, "psl") ?? "alternate spelling"));
            }
        }

        return DistinctForms(result);
    }

    private static List<DictionaryWordForm> ParseInflections(JsonElement entry)
    {
        var result = new List<DictionaryWordForm>();
        CollectInflections(entry, result);
        return DistinctForms(result);
    }

    private static void CollectInflections(JsonElement node, List<DictionaryWordForm> output)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            if (TryGetProperty(node, "ins", out var inflections) &&
                inflections.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in inflections.EnumerateArray())
                {
                    var word = CleanHeadword(ReadString(item, "if") ?? "");
                    if (string.IsNullOrWhiteSpace(word))
                        continue;

                    var label = ReadString(item, "il");
                    var pluralLabel = ReadString(item, "spl");
                    if (!string.IsNullOrWhiteSpace(pluralLabel))
                        label = string.IsNullOrWhiteSpace(label) ? pluralLabel : label + ", " + pluralLabel;
                    output.Add(new DictionaryWordForm(word, label));
                }
            }

            foreach (var property in node.EnumerateObject())
            {
                if (!property.NameEquals("ins"))
                    CollectInflections(property.Value, output);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in node.EnumerateArray())
                CollectInflections(child, output);
        }
    }

    private static List<DictionaryWordForm> ParseUndefinedRunOns(JsonElement entry)
    {
        var result = new List<DictionaryWordForm>();
        if (!TryGetProperty(entry, "uros", out var runOns) ||
            runOns.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var runOn in runOns.EnumerateArray())
        {
            var word = CleanHeadword(ReadString(runOn, "ure") ?? "");
            if (!string.IsNullOrWhiteSpace(word))
                result.Add(new DictionaryWordForm(word, ReadString(runOn, "fl")));
        }

        return DistinctForms(result);
    }

    private static List<DictionaryPhrase> ParseDefinedRunOns(JsonElement entry)
    {
        var result = new List<DictionaryPhrase>();
        if (!TryGetProperty(entry, "dros", out var runOns) ||
            runOns.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var runOn in runOns.EnumerateArray())
        {
            if (runOn.ValueKind != JsonValueKind.Object)
                continue;

            var phrase = CleanHeadword(ReadString(runOn, "drp") ?? "");
            if (string.IsNullOrWhiteSpace(phrase))
                continue;

            var senses = new List<DictionarySense>();
            if (TryGetProperty(runOn, "def", out var definitions) &&
                definitions.ValueKind == JsonValueKind.Array)
            {
                foreach (var section in definitions.EnumerateArray())
                {
                    if (section.ValueKind == JsonValueKind.Object &&
                        TryGetProperty(section, "sseq", out var sequence))
                    {
                        CollectSenseTokens(sequence, senses, ReadLabels(section), ReadString(section, "vd"));
                    }
                }
            }

            result.Add(new DictionaryPhrase(phrase, ReadString(runOn, "fl") ?? "", senses));
        }

        return result;
    }

    private static string? ParseEtymology(JsonElement entry)
    {
        if (!TryGetProperty(entry, "et", out var etymology))
            return null;

        var value = ReadTextTokens(etymology);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string ReadTextTokens(JsonElement tokens)
    {
        var text = new StringBuilder();
        CollectTextTokens(tokens, text);
        return NormalizeSpaces(text.ToString());
    }

    private static void CollectTextTokens(JsonElement node, StringBuilder output)
    {
        if (node.ValueKind != JsonValueKind.Array)
            return;

        if (node.GetArrayLength() >= 2 && node[0].ValueKind == JsonValueKind.String)
        {
            if ((node[0].GetString() is "text" or "t") && node[1].ValueKind == JsonValueKind.String)
                output.Append(' ').Append(CleanMarkup(node[1].GetString() ?? ""));
            return;
        }

        foreach (var child in node.EnumerateArray())
            CollectTextTokens(child, output);
    }

    private static List<string> ParseSupplementalExamples(JsonElement entry)
    {
        var result = new List<string>();
        if (TryGetProperty(entry, "suppl", out var supplemental) &&
            TryGetProperty(supplemental, "examples", out var examples) &&
            examples.ValueKind == JsonValueKind.Array)
        {
            foreach (var example in examples.EnumerateArray())
            {
                var value = ReadString(example, "t");
                if (!string.IsNullOrWhiteSpace(value))
                    result.Add(CleanMarkup(value));
            }
        }

        return Distinct(result);
    }

    private static List<DictionaryParagraph> ParseParagraphs(JsonElement entry, string propertyName)
    {
        var result = new List<DictionaryParagraph>();
        if (!TryGetProperty(entry, propertyName, out var paragraphs))
            return result;

        if (paragraphs.ValueKind == JsonValueKind.Object)
        {
            AddParagraph(paragraphs, result);
        }
        else if (paragraphs.ValueKind == JsonValueKind.Array)
        {
            foreach (var paragraph in paragraphs.EnumerateArray())
            {
                if (paragraph.ValueKind == JsonValueKind.Object)
                    AddParagraph(paragraph, result);
            }
        }

        return result;
    }

    private static void AddParagraph(JsonElement paragraph, List<DictionaryParagraph> output)
    {
        var examples = new List<string>();
        var text = TryGetProperty(paragraph, "pt", out var paragraphText)
            ? ReadDataText(paragraphText, examples)
            : "";
        var heading = CleanMarkup(ReadString(paragraph, "pl") ?? "");
        var crossReferences = ReadStringArray(paragraph, "sarefs");
        if (!string.IsNullOrWhiteSpace(text) || examples.Count > 0 || crossReferences.Count > 0)
            output.Add(new DictionaryParagraph(heading, text, Distinct(examples), crossReferences));
    }

    private static List<DictionaryQuote> ParseQuotes(JsonElement entry)
    {
        var result = new List<DictionaryQuote>();
        if (!TryGetProperty(entry, "quotes", out var quotes) ||
            quotes.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var quote in quotes.EnumerateArray())
        {
            var text = CleanMarkup(ReadString(quote, "t") ?? "");
            if (string.IsNullOrWhiteSpace(text))
                continue;

            var attribution = TryGetProperty(quote, "aq", out var aq) ? aq : default;
            result.Add(new DictionaryQuote(
                text,
                CleanOptional(ReadString(attribution, "auth")),
                CleanOptional(ReadString(attribution, "source")),
                CleanOptional(ReadString(attribution, "aqdate"))));
        }

        return result;
    }

    private static DictionaryArtwork? ParseArtwork(JsonElement entry)
    {
        if (!TryGetProperty(entry, "art", out var art))
            return null;

        var id = ReadString(art, "artid");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        return new DictionaryArtwork(id, CleanOptional(ReadString(art, "capt")));
    }

    private static List<DictionaryTable> ParseTables(JsonElement entry)
    {
        var result = new List<DictionaryTable>();
        if (!TryGetProperty(entry, "table", out var tables))
            return result;

        if (tables.ValueKind == JsonValueKind.Array)
        {
            foreach (var table in tables.EnumerateArray())
                AddTable(table, result);
        }
        else if (tables.ValueKind == JsonValueKind.Object)
        {
            AddTable(tables, result);
        }

        return result;
    }

    private static void AddTable(JsonElement table, List<DictionaryTable> output)
    {
        var id = ReadString(table, "tableid");
        if (!string.IsNullOrWhiteSpace(id))
            output.Add(new DictionaryTable(id, ReadString(table, "displayname") ?? "Table"));
    }

    private static string? CleanOptional(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var cleaned = CleanMarkup(value);
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static List<DictionaryCrossReference> ParseCognateCrossReferences(JsonElement entry)
    {
        var result = new List<DictionaryCrossReference>();
        if (!TryGetProperty(entry, "cxs", out var sections) ||
            sections.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var section in sections.EnumerateArray())
        {
            var label = CleanMarkup(ReadString(section, "cxl") ?? "variant of");
            if (!TryGetProperty(section, "cxtis", out var targets) ||
                targets.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var target in targets.EnumerateArray())
            {
                var word = CleanMarkup(ReadString(target, "cxt") ?? "");
                if (string.IsNullOrWhiteSpace(word))
                    continue;

                var targetId = ReadString(target, "cxr");
                if (string.IsNullOrWhiteSpace(targetId))
                    targetId = word;

                result.Add(new DictionaryCrossReference(
                    label,
                    word,
                    targetId,
                    CleanOptional(ReadString(target, "cxn"))));
            }
        }

        return result
            .GroupBy(reference => reference.TargetId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private static List<string> ParseCrossReferences(JsonElement entry)
    {
        var result = new List<string>();
        AddStringArray(entry, "dxnls", result);
        AddStringArray(entry, "srefs", result);
        return Distinct(result.Select(CleanMarkup));
    }

    private static List<string> ReadLabels(JsonElement element)
    {
        var result = new List<string>();
        AddStringArray(element, "lbs", result);
        AddStringArray(element, "sls", result);

        var psl = ReadString(element, "psl");
        if (!string.IsNullOrWhiteSpace(psl))
            result.Add(psl);

        var sgram = ReadString(element, "sgram");
        if (!string.IsNullOrWhiteSpace(sgram))
            result.Add(sgram);

        return Distinct(result);
    }

    private static void AddStringArray(JsonElement element, string propertyName, List<string> output)
    {
        if (!TryGetProperty(element, propertyName, out var values) ||
            values.ValueKind != JsonValueKind.Array)
            return;

        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                var label = value.GetString();
                if (!string.IsNullOrWhiteSpace(label))
                    output.Add(label);
            }
        }
    }

    private static List<string> ReadStringArray(JsonElement element, string propertyName)
    {
        var result = new List<string>();
        AddStringArray(element, propertyName, result);
        return Distinct(result);
    }

    private static List<string> ReadStringArrayPath(JsonElement element, string parent, string child)
    {
        var result = new List<string>();
        if (TryGetProperty(element, parent, out var nested))
            AddStringArray(nested, child, result);
        return Distinct(result);
    }

    private static int? ReadInt(JsonElement element, string name)
    {
        return TryGetProperty(element, name, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt32(out var number)
            ? number
            : null;
    }

    private static string? ReadPathString(JsonElement element, string parent, string child) =>
        TryGetProperty(element, parent, out var nested) ? ReadString(nested, child) : null;

    private static string? ReadString(JsonElement element, string name) =>
        TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value))
            return true;
        value = default;
        return false;
    }

    private static string CleanHeadword(string value) =>
        Regex.Replace(value.Replace("*", "", StringComparison.Ordinal), @"\s+", " ").Trim();

    private static string BuildAudioUrl(string? audio)
    {
        if (string.IsNullOrWhiteSpace(audio))
            return "";

        string directory = audio.StartsWith("bix", StringComparison.OrdinalIgnoreCase) ? "bix"
            : audio.StartsWith("gg", StringComparison.OrdinalIgnoreCase) ? "gg"
            : char.IsDigit(audio[0]) || !char.IsLetter(audio[0]) ? "number"
            : audio[..1].ToLowerInvariant();

        return $"https://media.merriam-webster.com/audio/prons/en/us/mp3/{directory}/{Uri.EscapeDataString(audio)}.mp3";
    }

    private static string CleanMarkup(string value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        // Cross-reference tokens contain the display word as one of their
        // pipe-separated fields. Keep that word instead of deleting the token.
        value = Regex.Replace(value, @"\{([a-zA-Z_]+)\|([^}]*)\}", match =>
        {
            var fields = match.Groups[2].Value.Split('|');
            // Merriam-Webster's token documentation defines field 2 as the
            // displayed link text; later fields are target IDs or sense metadata.
            foreach (var field in fields)
            {
                var candidate = field.Trim();
                if (candidate.Length > 0)
                    return candidate;
            }
            return "";
        });

        value = value.Replace("{bc}", " : ", StringComparison.Ordinal)
                     .Replace("{ldquo}", "“", StringComparison.Ordinal)
                     .Replace("{rdquo}", "”", StringComparison.Ordinal)
                     .Replace("{p_br}", " ", StringComparison.Ordinal)
                     .Replace("{inf}", "", StringComparison.Ordinal);

        // Remove remaining formatting/control tokens such as {it}, {/it},
        // {wi}, {/wi}, {phrase}, {/phrase}, and date markup.
        value = Regex.Replace(value, @"\{/?[a-zA-Z_]+(?:\|\|[^}]*)?\}", "");
        value = Regex.Replace(value, @"\s+", " ");
        return value.Trim();
    }

    private static string NormalizeSpaces(string value) =>
        Regex.Replace(value ?? "", @"\s+", " ").Trim();

    private static List<string> MergeDistinct(
        IReadOnlyList<string> first,
        IReadOnlyList<string> second) =>
        Distinct(first.Concat(second));

    private static List<string> Distinct(IEnumerable<string> values) =>
        values.Where(value => !string.IsNullOrWhiteSpace(value))
              .Select(value => value.Trim())
              .Distinct(StringComparer.OrdinalIgnoreCase)
              .ToList();

    private static List<DictionaryWordForm> DistinctForms(IEnumerable<DictionaryWordForm> values) =>
        values.Where(value => !string.IsNullOrWhiteSpace(value.Word))
              .GroupBy(value => value.Word, StringComparer.OrdinalIgnoreCase)
              .Select(group => group.First())
              .ToList();
}
