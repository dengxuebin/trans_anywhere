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
        if (cached is not null && DateTimeOffset.UtcNow - cached.FetchedAtUtc <= FreshCacheAge)
            return new OpenDictionaryLookupResult(cached.Payload, true, false, cached.FetchedAtUtc);

        Exception? lastError = null;
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);

            try
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get, ApiBase + Uri.EscapeDataString(normalized));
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
                        $"Open Dictionary API returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
                    if (attempt < MaxAttempts)
                    {
                        await Task.Delay(GetRetryDelay(response, attempt), cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    break;
                }

                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException(
                        $"Open Dictionary API returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");

                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var payload = await JsonSerializer.DeserializeAsync<OpenDictionaryPayload>(
                    stream, JsonOptions, timeout.Token).ConfigureAwait(false);

                if (payload is null || payload.Entries.Count == 0)
                    return null;

                var envelope = new CacheEnvelope
                {
                    FetchedAtUtc = DateTimeOffset.UtcNow,
                    Payload = payload
                };
                await WriteCacheAsync(normalized, envelope, cancellationToken).ConfigureAwait(false);
                return new OpenDictionaryLookupResult(payload, false, false, envelope.FetchedAtUtc);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
            {
                lastError = new TimeoutException(
                    $"Open Dictionary API did not finish responding within {RequestTimeout.TotalSeconds:0} seconds.", ex);
            }
            catch (HttpRequestException ex)
            {
                lastError = ex;
            }

            if (attempt < MaxAttempts)
                await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), cancellationToken).ConfigureAwait(false);
        }

        if (cached is not null && DateTimeOffset.UtcNow - cached.FetchedAtUtc <= StaleCacheAge)
            return new OpenDictionaryLookupResult(cached.Payload, true, true, cached.FetchedAtUtc);

        throw new InvalidOperationException(
            "Open Dictionary API is currently unavailable. Check the internet connection, DNS, proxy or firewall, then try again.",
            lastError);
    }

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
        "WinLens", "DictionaryCache", "OpenDictionary");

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
