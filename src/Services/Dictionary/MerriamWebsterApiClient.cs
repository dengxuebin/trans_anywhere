using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinLens.Services.Dictionary;

/// <summary>
/// Shared resilient HTTP transport for Merriam-Webster's official JSON APIs.
/// Retries transient transport failures and keeps a bounded timeout for the
/// complete response body (not just receipt of response headers).
/// </summary>
internal static class MerriamWebsterApiClient
{
    private static readonly HttpClient Http = new()
    {
        // The per-attempt cancellation token below covers headers and body reads.
        Timeout = Timeout.InfiniteTimeSpan
    };

    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(30);
    private const int MaxAttempts = 2;

    public static async Task<JsonDocument> GetJsonAsync(
        string reference,
        string word,
        string apiKey,
        string productName,
        CancellationToken cancellationToken = default)
    {
        var url = $"https://www.dictionaryapi.com/api/v3/references/{reference}/json/" +
                  Uri.EscapeDataString(word) + "?key=" + Uri.EscapeDataString(apiKey);

        Exception? lastTransportError = null;

        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AttemptTimeout);

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("WinLens/1.0 (dictionary lookup)");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var response = await Http.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token).ConfigureAwait(false);

                if (IsTransient(response.StatusCode) && attempt < MaxAttempts)
                {
                    await Task.Delay(GetRetryDelay(response, attempt), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    var message = response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                            $"Merriam-Webster rejected the {productName} API key. Check that this key belongs to the {productName} reference.",
                        HttpStatusCode.TooManyRequests =>
                            $"Merriam-Webster's {productName} API rate limit was reached. Check the daily allowance and try again later.",
                        HttpStatusCode.NotFound =>
                            $"Merriam-Webster's {productName} API endpoint or entry was not found (HTTP 404).",
                        _ =>
                            $"Merriam-Webster's {productName} API returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase})."
                    };

                    throw new InvalidOperationException(message);
                }

                await using var stream = await response.Content
                    .ReadAsStreamAsync(timeout.Token)
                    .ConfigureAwait(false);

                return await JsonDocument.ParseAsync(
                    stream,
                    cancellationToken: timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
            {
                lastTransportError = ex;
                if (attempt < MaxAttempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                throw new TimeoutException(
                    $"Merriam-Webster's {productName} API did not finish responding within " +
                    $"{AttemptTimeout.TotalSeconds:0} seconds. WinLens retried once. " +
                    "Check that dictionaryapi.com is reachable on this network; a VPN, proxy, " +
                    "firewall or DNS filter may be blocking the API. The API key was not changed.",
                    ex);
            }
            catch (HttpRequestException ex)
            {
                lastTransportError = ex;
                if (attempt < MaxAttempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                throw new InvalidOperationException(
                    $"Could not connect to Merriam-Webster's {productName} API. " +
                    "Check internet access, DNS, proxy or firewall settings for dictionaryapi.com. " +
                    "This is a connection failure, not proof that the API key is invalid.",
                    ex);
            }
        }

        throw new InvalidOperationException(
            $"The Merriam-Webster {productName} request failed.",
            lastTransportError);
    }

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        int code = (int)statusCode;
        return statusCode == HttpStatusCode.RequestTimeout ||
               code == 429 ||
               code >= 500;
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is TimeSpan delta)
            return TimeSpan.FromMilliseconds(Math.Clamp(delta.TotalMilliseconds, 250, 3000));

        if (retryAfter?.Date is DateTimeOffset date)
        {
            var remaining = date - DateTimeOffset.UtcNow;
            return TimeSpan.FromMilliseconds(Math.Clamp(remaining.TotalMilliseconds, 250, 3000));
        }

        return TimeSpan.FromSeconds(attempt);
    }
}
