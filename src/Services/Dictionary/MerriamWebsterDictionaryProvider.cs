using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WinLens.Services.Dictionary;

/// <summary>
/// Official Merriam-Webster's Collegiate Dictionary API client.
/// The API key belongs to the user and is never logged.
/// </summary>
public sealed class MerriamWebsterDictionaryProvider
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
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
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return ParseResponse(document.RootElement);
    }

    private static string NormalizeQuery(string? value)
    {
        value = (value ?? "").Trim();
        // A selection lookup is for a headword or short expression, not a paragraph.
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
                if (!string.IsNullOrWhiteSpace(candidate) && suggestions.Count < 12)
                    suggestions.Add(candidate);
                continue;
            }

            if (item.ValueKind != JsonValueKind.Object)
                continue;

            string headword = ReadPathString(item, "hwi", "hw") ??
                              ReadPathString(item, "meta", "id") ??
                              "Entry";
            headword = headword.Replace("*", "", StringComparison.Ordinal);

            string partOfSpeech = ReadString(item, "fl") ?? "";
            string? pronunciation = null;
            string? audioUrl = null;
            if (TryGetProperty(item, "hwi", out var hwi) &&
                TryGetProperty(hwi, "prs", out var pronunciations) &&
                pronunciations.ValueKind == JsonValueKind.Array &&
                pronunciations.GetArrayLength() > 0)
            {
                var first = pronunciations[0];
                pronunciation = ReadString(first, "mw");
                if (TryGetProperty(first, "sound", out var sound))
                    audioUrl = BuildAudioUrl(ReadString(sound, "audio"));
            }

            var definitions = new List<string>();
            if (TryGetProperty(item, "shortdef", out var shortDefinitions) &&
                shortDefinitions.ValueKind == JsonValueKind.Array)
            {
                foreach (var definition in shortDefinitions.EnumerateArray())
                {
                    if (definition.ValueKind != JsonValueKind.String)
                        continue;
                    var cleaned = CleanDictionaryMarkup(definition.GetString() ?? "");
                    if (!string.IsNullOrWhiteSpace(cleaned))
                        definitions.Add(cleaned);
                }
            }

            var examples = new List<string>();
            if (TryGetProperty(item, "def", out var definitionTree))
                CollectExamples(definitionTree, examples);

            if (definitions.Count == 0 && examples.Count == 0)
                continue;

            entries.Add(new DictionaryEntry(
                headword,
                partOfSpeech,
                pronunciation,
                audioUrl,
                definitions.Take(12).ToArray(),
                examples.Take(8).ToArray()));

            if (entries.Count >= 8)
                break;
        }

        return new DictionaryLookupResponse(entries, suggestions);
    }

    private static void CollectExamples(JsonElement element, List<string> examples)
    {
        if (examples.Count >= 8)
            return;

        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryGetProperty(element, "vis", out var visibleExamples) &&
                visibleExamples.ValueKind == JsonValueKind.Array)
            {
                foreach (var example in visibleExamples.EnumerateArray())
                {
                    if (TryGetProperty(example, "t", out var text) && text.ValueKind == JsonValueKind.String)
                    {
                        var cleaned = CleanDictionaryMarkup(text.GetString() ?? "");
                        if (!string.IsNullOrWhiteSpace(cleaned) && !examples.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
                            examples.Add(cleaned);
                        if (examples.Count >= 8)
                            return;
                    }
                }
            }

            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("vis"))
                    continue;
                CollectExamples(property.Value, examples);
                if (examples.Count >= 8)
                    return;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                CollectExamples(child, examples);
                if (examples.Count >= 8)
                    return;
            }
        }
    }

    private static string? BuildAudioUrl(string? audio)
    {
        if (string.IsNullOrWhiteSpace(audio))
            return null;

        string first = audio[..1].ToLowerInvariant();
        string directory = audio.StartsWith("bix", StringComparison.OrdinalIgnoreCase) ? "bix"
            : audio.StartsWith("gg", StringComparison.OrdinalIgnoreCase) ? "gg"
            : char.IsDigit(audio[0]) || !char.IsLetter(audio[0]) ? "number"
            : first;

        return $"https://media.merriam-webster.com/audio/prons/en/us/mp3/{directory}/{Uri.EscapeDataString(audio)}.mp3";
    }

    private static string CleanDictionaryMarkup(string value)
    {
        value = value.Replace("{bc}", ": ", StringComparison.Ordinal)
                     .Replace("{it}", "", StringComparison.Ordinal)
                     .Replace("{/it}", "", StringComparison.Ordinal)
                     .Replace("{wi}", "", StringComparison.Ordinal)
                     .Replace("{/wi}", "", StringComparison.Ordinal);
        value = Regex.Replace(value, @"\{[^}]*\}", "");
        value = Regex.Replace(value, @"\s+", " ").Trim();
        return value;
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
}
