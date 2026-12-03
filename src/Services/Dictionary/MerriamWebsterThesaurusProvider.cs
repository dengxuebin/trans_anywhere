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
/// Client for Merriam-Webster's official Collegiate Thesaurus API.
/// Preserves synonym / antonym groups under each sense instead of flattening
/// the complete entry into a single undifferentiated word list.
/// </summary>
public sealed class MerriamWebsterThesaurusProvider
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private const string ApiRoot = "https://www.dictionaryapi.com/api/v3/references/thesaurus/json/";

    public async Task<ThesaurusLookupResponse> LookupAsync(
        string word,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        word = NormalizeQuery(word);
        apiKey = apiKey?.Trim() ?? "";

        if (word.Length == 0)
            throw new ArgumentException("Enter a word to look up.", nameof(word));
        if (apiKey.Length == 0)
            throw new InvalidOperationException("Add your Merriam-Webster Collegiate Thesaurus API key in WinLens Settings.");

        var url = ApiRoot + Uri.EscapeDataString(word) + "?key=" + Uri.EscapeDataString(apiKey);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("WinLens/1.0 (thesaurus lookup)");

        using var response = await Http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var message = response.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                    "Merriam-Webster rejected the Thesaurus API key. Check that you selected Collegiate Thesaurus.",
                System.Net.HttpStatusCode.TooManyRequests =>
                    "The Merriam-Webster Thesaurus API query limit may have been reached. Try again later.",
                _ => $"Merriam-Webster Thesaurus returned HTTP {(int)response.StatusCode}."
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

    private static ThesaurusLookupResponse ParseResponse(JsonElement root)
    {
        var entries = new List<ThesaurusEntry>();
        var suggestions = new List<string>();

        if (root.ValueKind != JsonValueKind.Array)
            return new ThesaurusLookupResponse(entries, suggestions);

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

            var senses = ParseSenses(item);
            var allSynonyms = ReadMetaWordList(item, "syns");
            var allAntonyms = ReadMetaWordList(item, "ants");

            if (senses.Count == 0 && allSynonyms.Count == 0 && allAntonyms.Count == 0)
                continue;

            entries.Add(new ThesaurusEntry(
                headword,
                ReadString(item, "fl") ?? "",
                senses,
                allSynonyms,
                allAntonyms));

            if (entries.Count >= 20)
                break;
        }

        return new ThesaurusLookupResponse(entries, suggestions);
    }

    private static List<ThesaurusSense> ParseSenses(JsonElement entry)
    {
        var result = new List<ThesaurusSense>();
        if (!TryGetProperty(entry, "def", out var sections) ||
            sections.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var section in sections.EnumerateArray())
        {
            if (section.ValueKind != JsonValueKind.Object ||
                !TryGetProperty(section, "sseq", out var sequence))
                continue;

            var divider = ReadString(section, "vd");
            CollectSenseTokens(sequence, result, divider);
        }

        return result;
    }

    private static void CollectSenseTokens(
        JsonElement node,
        List<ThesaurusSense> output,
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
                        output.Add(ParseSense(value, divider));
                    return;
                }

                if (tag == "bs")
                {
                    if (TryGetProperty(value, "sense", out var binding) &&
                        binding.ValueKind == JsonValueKind.Object)
                        output.Add(ParseSense(binding, divider));
                    else
                        CollectSenseTokens(value, output, divider);
                    return;
                }

                if (tag == "pseq")
                {
                    CollectSenseTokens(value, output, divider);
                    return;
                }
            }

            foreach (var child in node.EnumerateArray())
                CollectSenseTokens(child, output, divider);
        }
        else if (node.ValueKind == JsonValueKind.Object)
        {
            if (TryGetProperty(node, "sense", out var sense) &&
                sense.ValueKind == JsonValueKind.Object)
            {
                output.Add(ParseSense(sense, divider));
                return;
            }

            foreach (var property in node.EnumerateObject())
                CollectSenseTokens(property.Value, output, divider);
        }
    }

    private static ThesaurusSense ParseSense(JsonElement sense, string? divider)
    {
        var examples = new List<string>();
        var definition = TryGetProperty(sense, "dt", out var dt)
            ? ReadDataText(dt, examples)
            : "";

        var subSenses = new List<ThesaurusSense>();
        if (TryGetProperty(sense, "sdsense", out var subSense) &&
            subSense.ValueKind == JsonValueKind.Object)
        {
            // sdsense is a second, explicitly divided definition, not a replacement
            // for the parent sense. Keep both in the result hierarchy.
            subSenses.Add(ParseSense(subSense, ReadString(subSense, "sd")));
        }

        var synonymRefs = ReadStringArray(sense, "srefs");

        return new ThesaurusSense(
            ReadString(sense, "sn") ?? "",
            divider,
            definition,
            Distinct(examples),
            ReadWordGroups(sense, "syn_list"),
            ReadWordGroups(sense, "sim_list"),
            ReadWordGroups(sense, "rel_list"),
            ReadWordGroups(sense, "phrase_list"),
            ReadWordGroups(sense, "near_list"),
            ReadWordGroups(sense, "ant_list"),
            ReadWordGroups(sense, "opp_list"),
            synonymRefs,
            subSenses);
    }

    private static List<ThesaurusWordGroup> ReadWordGroups(JsonElement parent, string propertyName)
    {
        var result = new List<ThesaurusWordGroup>();
        if (!TryGetProperty(parent, propertyName, out var groups) ||
            groups.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var group in groups.EnumerateArray())
        {
            var words = new List<ThesaurusWord>();

            if (group.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in group.EnumerateArray())
                    AddThesaurusWord(item, words);
            }
            else
            {
                AddThesaurusWord(group, words);
            }

            var distinct = words
                .Where(word => !string.IsNullOrWhiteSpace(word.Word))
                .GroupBy(word => word.Word, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToArray();

            if (distinct.Length > 0)
                result.Add(new ThesaurusWordGroup(distinct));
        }

        return result;
    }

    private static void AddThesaurusWord(JsonElement item, List<ThesaurusWord> output)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return;

        var word = CleanMarkup(ReadString(item, "wd") ?? "");
        if (string.IsNullOrWhiteSpace(word))
            return;

        var labels = new List<string>();
        if (TryGetProperty(item, "wsls", out var wsls))
        {
            var label = ReadString(wsls, "wsl");
            if (!string.IsNullOrWhiteSpace(label))
                labels.Add(CleanMarkup(label));
        }

        var variants = new List<string>();
        if (TryGetProperty(item, "wvrs", out var wordVariants) &&
            wordVariants.ValueKind == JsonValueKind.Array)
        {
            foreach (var variant in wordVariants.EnumerateArray())
            {
                var value = ReadString(variant, "wva");
                var variantLabel = ReadString(variant, "wvl");
                if (!string.IsNullOrWhiteSpace(value))
                    variants.Add((string.IsNullOrWhiteSpace(variantLabel) ? "" : variantLabel + " ") +
                                 CleanMarkup(value));
            }
        }

        if (TryGetProperty(item, "wvbvrs", out var verbVariants) &&
            verbVariants.ValueKind == JsonValueKind.Array)
        {
            foreach (var variant in verbVariants.EnumerateArray())
            {
                var value = ReadString(variant, "wvbva");
                var variantLabel = ReadString(variant, "wvbvl");
                if (!string.IsNullOrWhiteSpace(value))
                    variants.Add((string.IsNullOrWhiteSpace(variantLabel) ? "" : variantLabel + " ") +
                                 CleanMarkup(value));
            }
        }

        output.Add(new ThesaurusWord(word, Distinct(labels), Distinct(variants)));
    }

    private static string ReadDataText(JsonElement node, List<string> examples)
    {
        var text = new StringBuilder();
        CollectDataTokens(node, text, examples);
        return NormalizeSpaces(text.ToString());
    }

    private static void CollectDataTokens(JsonElement node, StringBuilder output, List<string> examples)
    {
        if (node.ValueKind != JsonValueKind.Array)
            return;

        if (node.GetArrayLength() >= 2 && node[0].ValueKind == JsonValueKind.String)
        {
            var tag = node[0].GetString();
            var value = node[1];

            if ((tag is "text" or "t") && value.ValueKind == JsonValueKind.String)
            {
                output.Append(' ').Append(CleanMarkup(value.GetString() ?? ""));
                return;
            }

            if (tag == "vis")
            {
                CollectExamples(value, examples);
                return;
            }

            CollectDataTokens(value, output, examples);
            return;
        }

        foreach (var child in node.EnumerateArray())
            CollectDataTokens(child, output, examples);
    }

    private static void CollectExamples(JsonElement node, List<string> output)
    {
        if (node.ValueKind != JsonValueKind.Array)
            return;

        foreach (var item in node.EnumerateArray())
        {
            var example = ReadString(item, "t");
            if (!string.IsNullOrWhiteSpace(example))
            {
                var cleaned = CleanMarkup(example);
                if (!string.IsNullOrWhiteSpace(cleaned))
                    output.Add(cleaned);
            }
        }
    }

    private static List<string> ReadMetaWordList(JsonElement entry, string propertyName)
    {
        var result = new List<string>();
        if (TryGetProperty(entry, "meta", out var meta) &&
            TryGetProperty(meta, propertyName, out var list))
            CollectStrings(list, result);

        return Distinct(result.Select(CleanMarkup));
    }

    private static void CollectStrings(JsonElement node, List<string> output)
    {
        if (node.ValueKind == JsonValueKind.String)
        {
            var value = node.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                output.Add(value);
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in node.EnumerateArray())
                CollectStrings(child, output);
        }
    }

    private static List<string> ReadStringArray(JsonElement parent, string propertyName)
    {
        var result = new List<string>();
        if (TryGetProperty(parent, propertyName, out var values) &&
            values.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in values.EnumerateArray())
            {
                if (value.ValueKind == JsonValueKind.String)
                    result.Add(value.GetString() ?? "");
            }
        }

        return Distinct(result);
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

    private static string CleanMarkup(string value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        value = Regex.Replace(value, @"\{([a-zA-Z_]+)\|([^}]*)\}", match =>
        {
            var fields = match.Groups[2].Value.Split('|');
            return fields.FirstOrDefault(field => !string.IsNullOrWhiteSpace(field))?.Trim() ?? "";
        });

        value = value.Replace("{bc}", " : ", StringComparison.Ordinal)
                     .Replace("{ldquo}", "“", StringComparison.Ordinal)
                     .Replace("{rdquo}", "”", StringComparison.Ordinal)
                     .Replace("{p_br}", " ", StringComparison.Ordinal)
                     .Replace("{inf}", "", StringComparison.Ordinal);

        value = Regex.Replace(value, @"\{/?[a-zA-Z_]+(?:\|\|[^}]*)?\}", "");
        return NormalizeSpaces(value);
    }

    private static string NormalizeSpaces(string? value) =>
        Regex.Replace(value ?? "", @"\s+", " ").Trim();

    private static List<string> Distinct(IEnumerable<string> values) =>
        values.Where(value => !string.IsNullOrWhiteSpace(value))
              .Select(value => value.Trim())
              .Distinct(StringComparer.OrdinalIgnoreCase)
              .ToList();
}
