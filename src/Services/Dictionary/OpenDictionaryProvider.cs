using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinLens.Services.Dictionary;

/// <summary>
/// Reads English dictionary data published by Open Dictionary API.
/// The source data is Wiktionary, extracted with Wiktextract by kaikki.org.
/// Dictionary content is CC BY-SA 4.0; individual audio files carry their own
/// attribution and license metadata.
/// </summary>
public sealed class OpenDictionaryProvider
{
    private const string ApiBase = "https://api.opendictionary.dev/api/v3/entries/en/";
    private static readonly TimeSpan FreshCacheAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan StaleCacheAge = TimeSpan.FromDays(30);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private const int MaxAttempts = 2;
    private const int MaxCacheFiles = 500;

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly Dictionary<string, CacheEnvelope> MemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim CacheGate = new(1, 1);

    public async Task<OpenDictionaryLookupResult?> LookupAsync(
        string word, CancellationToken cancellationToken = default)
    {
        string normalized = NormalizeWord(word);
        if (normalized.Length == 0)
            throw new ArgumentException("Enter a word or short phrase to look up.", nameof(word));
        if (normalized.Length > 100)
            throw new ArgumentException("Open Dictionary lookup supports words and short phrases up to 100 characters.", nameof(word));

        CacheEnvelope? cached = await ReadCacheAsync(normalized, cancellationToken).ConfigureAwait(false);
        bool cachedHasDefinitions = cached is not null && HasDefinitions(cached.Payload);
        if (cachedHasDefinitions &&
            DateTimeOffset.UtcNow - cached!.FetchedAtUtc <= FreshCacheAge)
        {
            return new OpenDictionaryLookupResult(cached.Payload, true, false, cached.FetchedAtUtc);
        }

        Exception? lastError = null;
        OpenDictionaryPayload? v3Payload = null;

        try
        {
            v3Payload = await FetchV3Async(normalized, cancellationToken).ConfigureAwait(false);
            if (v3Payload is not null)
            {
                NormalizePayload(v3Payload);
                if (HasDefinitions(v3Payload))
                {
                    var envelope = new CacheEnvelope
                    {
                        FetchedAtUtc = DateTimeOffset.UtcNow,
                        Payload = v3Payload
                    };
                    await WriteCacheAsync(normalized, envelope, cancellationToken).ConfigureAwait(false);
                    return new OpenDictionaryLookupResult(
                        v3Payload, false, false, envelope.FetchedAtUtc);
                }

                lastError = new InvalidOperationException(
                    "Open Dictionary API v3 returned source metadata but no usable definitions. Trying its v2 compatibility endpoint.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (
            ex is HttpRequestException or TimeoutException or JsonException or InvalidOperationException)
        {
            lastError = ex;
        }

        try
        {
            OpenDictionaryPayload? v2Payload =
                await FetchV2Async(normalized, cancellationToken).ConfigureAwait(false);

            if (v2Payload is not null && HasDefinitions(v2Payload))
            {
                var envelope = new CacheEnvelope
                {
                    FetchedAtUtc = DateTimeOffset.UtcNow,
                    Payload = v2Payload
                };
                await WriteCacheAsync(normalized, envelope, cancellationToken).ConfigureAwait(false);
                return new OpenDictionaryLookupResult(
                    v2Payload, false, false, envelope.FetchedAtUtc);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (
            ex is HttpRequestException or TimeoutException or JsonException or InvalidOperationException)
        {
            lastError = ex;
        }

        if (cachedHasDefinitions &&
            DateTimeOffset.UtcNow - cached!.FetchedAtUtc <= StaleCacheAge)
        {
            return new OpenDictionaryLookupResult(cached.Payload, true, true, cached.FetchedAtUtc);
        }

        if (v3Payload is null && lastError is null)
            return null;

        throw new InvalidOperationException(
            "Open Dictionary did not return usable definitions from either the full v3 endpoint or the v2 compatibility endpoint. Check the connection and try again.",
            lastError);
    }

    private static async Task<OpenDictionaryPayload?> FetchV3Async(
        string word, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);

            try
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get, ApiBase + Uri.EscapeDataString(word));
                request.Headers.UserAgent.ParseAdd(
                    "WinLens/1.0 (+https://github.com/dengxuebin/trans_anywhere; dictionary lookup)");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var response = await Http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotFound)
                    return null;

                if (IsTransient(response.StatusCode))
                {
                    lastError = new HttpRequestException(
                        $"Open Dictionary API v3 returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
                    if (attempt < MaxAttempts)
                    {
                        await Task.Delay(GetRetryDelay(response, attempt), cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    break;
                }

                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException(
                        $"Open Dictionary API v3 returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");

                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var payload = await JsonSerializer.DeserializeAsync<OpenDictionaryPayload>(
                    stream, JsonOptions, timeout.Token).ConfigureAwait(false);

                if (payload is null)
                    throw new JsonException("Open Dictionary API v3 returned an empty JSON response.");

                payload.ApiVersion = "v3";
                NormalizePayload(payload);
                return payload;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
            {
                lastError = new TimeoutException(
                    $"Open Dictionary API v3 did not finish responding within {RequestTimeout.TotalSeconds:0} seconds.", ex);
            }
            catch (HttpRequestException ex)
            {
                lastError = ex;
            }

            if (attempt < MaxAttempts)
                await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException("Open Dictionary API v3 request failed.", lastError);
    }

    private static async Task<OpenDictionaryPayload?> FetchV2Async(
        string word, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);

            try
            {
                string url = "https://api.opendictionary.dev/api/v2/entries/en/" +
                             Uri.EscapeDataString(word);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd(
                    "WinLens/1.0 (+https://github.com/dengxuebin/trans_anywhere; dictionary lookup)");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var response = await Http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotFound)
                    return null;

                if (IsTransient(response.StatusCode))
                {
                    lastError = new HttpRequestException(
                        $"Open Dictionary API v2 returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
                    if (attempt < MaxAttempts)
                    {
                        await Task.Delay(GetRetryDelay(response, attempt), cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    break;
                }

                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException(
                        $"Open Dictionary API v2 returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");

                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(
                    stream, cancellationToken: timeout.Token).ConfigureAwait(false);

                return ParseV2Payload(document.RootElement, word);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
            {
                lastError = new TimeoutException(
                    $"Open Dictionary API v2 did not finish responding within {RequestTimeout.TotalSeconds:0} seconds.", ex);
            }
            catch (HttpRequestException ex)
            {
                lastError = ex;
            }
            catch (JsonException ex)
            {
                lastError = ex;
            }

            if (attempt < MaxAttempts)
                await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException("Open Dictionary API v2 compatibility request failed.", lastError);
    }

    private static OpenDictionaryPayload? ParseV2Payload(JsonElement root, string requestedWord)
    {
        if (root.ValueKind != JsonValueKind.Array)
            throw new JsonException("Open Dictionary API v2 returned an unexpected response shape.");

        var payload = new OpenDictionaryPayload
        {
            Word = requestedWord,
            ApiVersion = "v2 compatibility fallback"
        };

        foreach (var item in root.EnumerateArray())
        {
            var entry = new OpenDictionaryEntry { Word = ReadString(item, "word") };

            string? phonetic = ReadString(item, "phonetic");
            if (!string.IsNullOrWhiteSpace(phonetic))
                entry.Pronunciations.Add(new OpenDictionaryPronunciation { Ipa = phonetic });

            if (TryGetProperty(item, "phonetics", out var phonetics) &&
                phonetics.ValueKind == JsonValueKind.Array)
            {
                foreach (var pronunciation in phonetics.EnumerateArray())
                {
                    string? text = ReadString(pronunciation, "text");
                    if (!string.IsNullOrWhiteSpace(text))
                        entry.Pronunciations.Add(new OpenDictionaryPronunciation { Ipa = text });

                    string? audioUrl = ReadString(pronunciation, "audio");
                    if (!string.IsNullOrWhiteSpace(audioUrl))
                    {
                        entry.Audio.Add(new OpenDictionaryAudio
                        {
                            Mp3Url = audioUrl,
                            SourceUrl = ReadString(pronunciation, "sourceUrl"),
                            License = ReadLicense(pronunciation)
                        });
                    }
                }
            }

            if (TryGetProperty(item, "meanings", out var meanings) &&
                meanings.ValueKind == JsonValueKind.Array)
            {
                foreach (var meaning in meanings.EnumerateArray())
                {
                    var part = new OpenDictionaryPartOfSpeech
                    {
                        PartOfSpeech = ReadString(meaning, "partOfSpeech"),
                        Relations = ReadRelations(meaning)
                    };

                    if (TryGetProperty(meaning, "definitions", out var definitions) &&
                        definitions.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var definition in definitions.EnumerateArray())
                        {
                            string? text = ReadString(definition, "definition");
                            if (string.IsNullOrWhiteSpace(text))
                                continue;

                            var sense = new OpenDictionarySense
                            {
                                Definition = text,
                                Relations = ReadRelations(definition)
                            };
                            string? example = ReadString(definition, "example");
                            if (!string.IsNullOrWhiteSpace(example))
                            {
                                sense.Examples.Add(new OpenDictionaryExample
                                {
                                    Text = example,
                                    Type = "example"
                                });
                            }
                            part.Senses.Add(sense);
                        }
                    }

                    if (part.Senses.Count > 0)
                        entry.PartsOfSpeech.Add(part);
                }
            }

            if (entry.PartsOfSpeech.Count > 0 ||
                entry.Pronunciations.Count > 0 ||
                entry.Audio.Count > 0)
                payload.Entries.Add(entry);

            if (payload.License is null)
                payload.License = ReadLicense(item);

            if (TryGetProperty(item, "sourceUrls", out var sources) &&
                sources.ValueKind == JsonValueKind.Array)
            {
                foreach (var source in sources.EnumerateArray())
                {
                    if (source.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(source.GetString()) &&
                        !payload.SourceUrls.Contains(source.GetString()!, StringComparer.OrdinalIgnoreCase))
                        payload.SourceUrls.Add(source.GetString()!);
                }
            }
        }

        return HasDefinitions(payload) ? payload : null;
    }

    private static OpenDictionaryRelations ReadRelations(JsonElement parent) => new()
    {
        Synonyms = ReadRelatedWords(parent, "synonyms"),
        Antonyms = ReadRelatedWords(parent, "antonyms")
    };

    private static List<OpenDictionaryRelatedWord> ReadRelatedWords(JsonElement parent, string property)
    {
        var result = new List<OpenDictionaryRelatedWord>();
        if (!TryGetProperty(parent, property, out var values) ||
            values.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var item in values.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                result.Add(new OpenDictionaryRelatedWord { Word = item.GetString() });
            else if (item.ValueKind == JsonValueKind.Object)
            {
                string? word = ReadString(item, "word");
                if (!string.IsNullOrWhiteSpace(word))
                    result.Add(new OpenDictionaryRelatedWord { Word = word });
            }
        }

        return result;
    }

    private static OpenDictionaryLicense? ReadLicense(JsonElement parent)
    {
        if (!TryGetProperty(parent, "license", out var license) ||
            license.ValueKind != JsonValueKind.Object)
            return null;

        return new OpenDictionaryLicense
        {
            Name = ReadString(license, "name"),
            Url = ReadString(license, "url")
        };
    }

    private static string? ReadString(JsonElement parent, string property) =>
        TryGetProperty(parent, property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryGetProperty(JsonElement parent, string property, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object)
        {
            foreach (var candidate in parent.EnumerateObject())
            {
                if (string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase))
                {
                    value = candidate.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static void NormalizePayload(OpenDictionaryPayload payload)
    {
        payload.Entries ??= new List<OpenDictionaryEntry>();
        payload.SourceUrls ??= new List<string>();

        foreach (var entry in payload.Entries)
        {
            entry.Pronunciations ??= new List<OpenDictionaryPronunciation>();
            entry.Audio ??= new List<OpenDictionaryAudio>();
            entry.PartsOfSpeech ??= new List<OpenDictionaryPartOfSpeech>();

            foreach (var part in entry.PartsOfSpeech)
            {
                part.Forms ??= new List<OpenDictionaryForm>();
                part.Senses ??= new List<OpenDictionarySense>();
                foreach (var sense in part.Senses)
                    sense.Examples ??= new List<OpenDictionaryExample>();
            }
        }
    }

    private static bool HasDefinitions(OpenDictionaryPayload? payload) =>
        payload?.Entries?.Any(entry =>
            entry.PartsOfSpeech?.Any(part =>
                part.Senses?.Any(sense =>
                    !string.IsNullOrWhiteSpace(sense.Definition)) == true) == true) == true;

    private static string NormalizeWord(string? word) =>
        (word ?? "").Trim().Normalize(NormalizationForm.FormC).Replace('\u2019', '\'');

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        int code = (int)statusCode;
        return statusCode == HttpStatusCode.RequestTimeout ||
               statusCode == HttpStatusCode.TooManyRequests || code >= 500;
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is TimeSpan delta)
            return TimeSpan.FromMilliseconds(Math.Clamp(delta.TotalMilliseconds, 250, 2500));
        if (retryAfter?.Date is DateTimeOffset date)
            return TimeSpan.FromMilliseconds(Math.Clamp((date - DateTimeOffset.UtcNow).TotalMilliseconds, 250, 2500));
        return TimeSpan.FromMilliseconds(350 * attempt);
    }

    private static async Task<CacheEnvelope?> ReadCacheAsync(string word, CancellationToken ct)
    {
        await CacheGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (MemoryCache.TryGetValue(word, out var memory))
                return memory;

            string path = CachePath(word);
            if (!File.Exists(path))
                return null;

            try
            {
                await using var stream = File.OpenRead(path);
                var item = await JsonSerializer.DeserializeAsync<CacheEnvelope>(
                    stream, JsonOptions, ct).ConfigureAwait(false);
                if (item?.Payload is null)
                    return null;
                MemoryCache[word] = item;
                return item;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }
        finally
        {
            CacheGate.Release();
        }
    }

    private static async Task WriteCacheAsync(string word, CacheEnvelope envelope, CancellationToken ct)
    {
        await CacheGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string directory = CacheDirectory();
            Directory.CreateDirectory(directory);
            string path = CachePath(word);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = File.Create(temporary))
                    await JsonSerializer.SerializeAsync(stream, envelope, JsonOptions, ct).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            MemoryCache[word] = envelope;
            PruneCache(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            MemoryCache[word] = envelope;
        }
        finally
        {
            CacheGate.Release();
        }
    }

    private static string CacheDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinLens", "DictionaryCache", "OpenDictionary-v2");

    private static string CachePath(string word)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(word.ToLowerInvariant()));
        return Path.Combine(CacheDirectory(), Convert.ToHexString(hash) + ".json");
    }

    private static void PruneCache(string directory)
    {
        try
        {
            var excess = new DirectoryInfo(directory).EnumerateFiles("*.json")
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Skip(MaxCacheFiles).ToArray();
            foreach (var file in excess)
            {
                try { file.Delete(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class CacheEnvelope
    {
        // System.Text.Json needs a public constructor to restore persisted cache entries.
        public CacheEnvelope() { }

        public DateTimeOffset FetchedAtUtc { get; set; }
        public OpenDictionaryPayload Payload { get; set; } = new();
    }
}

public sealed record OpenDictionaryLookupResult(
    OpenDictionaryPayload Payload, bool FromCache, bool IsStale, DateTimeOffset FetchedAtUtc);

public sealed class OpenDictionaryPayload
{
    public string Word { get; set; } = "";
    public string ApiVersion { get; set; } = "v3";
    public OpenDictionaryLicense? License { get; set; }
    public List<string> SourceUrls { get; set; } = new();
    public List<OpenDictionaryEntry> Entries { get; set; } = new();
}

public sealed class OpenDictionaryLicense
{
    public string? Name { get; set; }
    public string? Url { get; set; }
}

public sealed class OpenDictionaryEntry
{
    public string? Word { get; set; }
    public string? Etymology { get; set; }
    public List<OpenDictionaryPronunciation> Pronunciations { get; set; } = new();
    public List<OpenDictionaryAudio> Audio { get; set; } = new();
    public List<OpenDictionaryPartOfSpeech> PartsOfSpeech { get; set; } = new();
    public List<string> Rhymes { get; set; } = new();
    public List<string> Homophones { get; set; } = new();
    public List<string> Hyphenation { get; set; } = new();
}

public sealed class OpenDictionaryPronunciation
{
    public string? Ipa { get; set; }
    public string? Enpr { get; set; }
    public List<string> Accents { get; set; } = new();
    public List<string> Tags { get; set; } = new();
    public string? Note { get; set; }
}

public sealed class OpenDictionaryAudio
{
    public string? File { get; set; }
    public string? Mp3Url { get; set; }
    public string? OggUrl { get; set; }
    public List<string> Accents { get; set; } = new();
    public List<string> Tags { get; set; } = new();
    public string? SourceUrl { get; set; }
    public OpenDictionaryLicense? License { get; set; }
    public string? Author { get; set; }
}

public sealed class OpenDictionaryPartOfSpeech
{
    public string? PartOfSpeech { get; set; }
    public string? Headword { get; set; }
    public List<OpenDictionaryForm> Forms { get; set; } = new();
    public OpenDictionaryRelations? Relations { get; set; }
    public List<OpenDictionarySense> Senses { get; set; } = new();
}

public sealed class OpenDictionaryForm
{
    public string? Form { get; set; }
    public List<string> Tags { get; set; } = new();
}

public sealed class OpenDictionarySense
{
    public string? Definition { get; set; }
    public List<string> ParentDefinitions { get; set; } = new();
    public List<string> Tags { get; set; } = new();
    public List<string> Topics { get; set; } = new();
    public string? Qualifier { get; set; }
    public List<OpenDictionaryExample> Examples { get; set; } = new();
    public OpenDictionaryRelations? Relations { get; set; }
    public string? FormOf { get; set; }
    public string? AltOf { get; set; }
}

public sealed class OpenDictionaryExample
{
    public string? Text { get; set; }
    public string? Type { get; set; }
    public string? Reference { get; set; }
    public string? Translation { get; set; }
}

public sealed class OpenDictionaryRelations
{
    public List<OpenDictionaryRelatedWord> Synonyms { get; set; } = new();
    public List<OpenDictionaryRelatedWord> Antonyms { get; set; } = new();
    public List<OpenDictionaryRelatedWord> Hypernyms { get; set; } = new();
    public List<OpenDictionaryRelatedWord> Hyponyms { get; set; } = new();
    public List<OpenDictionaryRelatedWord> Meronyms { get; set; } = new();
    public List<OpenDictionaryRelatedWord> Holonyms { get; set; } = new();
    public List<OpenDictionaryRelatedWord> Troponyms { get; set; } = new();
    public List<OpenDictionaryRelatedWord> CoordinateTerms { get; set; } = new();
    public List<OpenDictionaryRelatedWord> Related { get; set; } = new();
    public List<OpenDictionaryRelatedWord> Derived { get; set; } = new();
}

public sealed class OpenDictionaryRelatedWord
{
    public string? Word { get; set; }
}
