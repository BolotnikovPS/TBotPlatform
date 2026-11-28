#nullable enable
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Net;
using TBotPlatform.Contracts.Bots.Config;
using TBotPlatform.Contracts.Bots.Constant;
using TBotPlatform.Extension;
using ComposableAsync;

namespace TBotPlatform.Common.Handlers;

internal class TelegramHttpHandler(ILogger<TelegramHttpHandler> logger, IDispatcher dispatcher, TBotSetting botSetting) : DelegatingHandler
{
    /// <summary>
    /// Bot API error envelopes are tiny; larger successful payloads (for example getUpdates batches)
    /// are not inspected, so they are never buffered a second time.
    /// </summary>
    private const long MaxInspectedBodyBytes = 8 * 1024;

    /// <summary>
    /// Marker header added to a <c>502</c> file-download response whose body names the CDN: retrying
    /// such a response is pointless (REQ-TB-36/REQ-TB-30), and the retry policy
    /// (<c>BotBuilder.GetRetryPolicy</c>) uses the marker to skip it. The header is synthetic — it is
    /// read from the in-memory <see cref="HttpResponseMessage"/> only and never leaves the process.
    /// </summary>
    internal const string NonRetryableHeader = "X-TB-Non-Retryable";

    internal const string NonRetryableCdnValue = "cdn";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var operationGuid = Guid.Empty;
        if (request.Headers.TryGetValues(DefaultHeadersConstant.ContextOperation, out var contextOperationValue) && Guid.TryParse(contextOperationValue.FirstOrDefault(), out operationGuid))
        {
            request.Headers.Remove(DefaultHeadersConstant.ContextOperation);
        }

        Exception? exception = null;
        HttpStatusCode? statusCode = null;
        TimeSpan? retryAfter = null;
        try
        {
            var response = await dispatcher.Enqueue(() => base.SendAsync(request, cancellationToken), cancellationToken);

            response = await AlignErrorStatusWithBodyAsync(response, request.RequestUri, cancellationToken);

            // P2-4 (REQ-TB-36/REQ-TB-30): a 502 on a file download whose body names the CDN is
            // deterministic (the file is not streamable by the gateway yet), so the retry policy must
            // not repeat it. The marker is put on the response before it bubbles up to the policy.
            await TryMarkCdnNotSupportedAsync(response, request.RequestUri, cancellationToken);

            statusCode = response.StatusCode;

            if (response.StatusCode == HttpStatusCode.TooManyRequests && response.Headers.RetryAfter.IsNotNull())
            {
                retryAfter = response.Headers.RetryAfter!.Delta;
            }

            if (botSetting.VerboseLog && request.Content.IsNotNull())
            {
                logger.LogDebug("{operationGuid} Request payload: {payload}", operationGuid, await request.Content!.ReadAsStringAsync(cancellationToken));
            }

            return response;
        }
        catch (Exception ex)
        {
            exception = ex;
            throw;
        }
        finally
        {
            var logLevel = exception.IsNotNull() ? LogLevel.Error : LogLevel.Debug;
            logger.Log(
                logLevel,
                exception,
                "{operationGuid} {method} {uri} {statusCode} {retryAfter}",
                operationGuid,
                request.Method,
                MaskBotToken(request.RequestUri),
                statusCode,
                retryAfter);
        }
    }

    /// <summary>
    /// A local Bot API server (tg-ws-proxy) answers HTTP 200 even for Bot API errors
    /// ({"ok":false,"error_code":…,"description":…}), while Telegram.Bot decides between success and
    /// error by the HTTP status alone: on 200 it expects "result" and otherwise fails with a generic
    /// "Required properties not found in response", losing error_code/description. The status is
    /// therefore aligned with the error_code from the body, so 401 (login required), 501 (method not
    /// implemented) and other errors stay distinguishable and reach the caller as ApiRequestException
    /// (REQ-08/REQ-09/REQ-11/REQ-13). Only method responses (/bot{token}/{method}) are inspected —
    /// file downloads (/file/bot{token}/{file_path}) are streamed as-is and never buffered.
    /// </summary>
    private static async Task<HttpResponseMessage> AlignErrorStatusWithBodyAsync(
        HttpResponseMessage response,
        Uri? requestUri,
        CancellationToken cancellationToken
        )
    {
        if (response.StatusCode != HttpStatusCode.OK
            || response.Content.IsNull()
            || !IsBotApiMethodRequest(requestUri)
            || response.Content!.Headers.ContentLength is > MaxInspectedBodyBytes)
        {
            return response;
        }

        // Buffering keeps the content readable for the library after it has been inspected here.
        await response.Content.LoadIntoBufferAsync(cancellationToken);

        var errorCode = ReadErrorCode(await response.Content.ReadAsStringAsync(cancellationToken));

        if (errorCode is >= 400 and <= 599)
        {
            response.StatusCode = (HttpStatusCode)errorCode.Value;
        }

        return response;
    }

    private static bool IsBotApiMethodRequest(Uri? uri)
        => uri?.AbsolutePath.StartsWith("/bot", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Whether the request is a file download (<c>{base}/file/bot{token}/{file_path}</c>).
    /// </summary>
    private static bool IsBotApiFileRequest(Uri? uri)
        => uri?.AbsolutePath.StartsWith("/file/bot", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// P2-4 (REQ-TB-36/REQ-TB-30): marks a <c>502</c> response of a file download whose (small) body
    /// names the CDN with the <see cref="NonRetryableHeader"/> marker, so the retry policy skips it.
    /// The body is buffered with an upper bound (error envelopes are tiny). A larger body is not
    /// inspected at all, so no marker is added and the response keeps its generic 502 (which the
    /// retry policy still treats as transient); this only affects an already failing download.
    /// </summary>
    private static async Task TryMarkCdnNotSupportedAsync(HttpResponseMessage response, Uri? requestUri, CancellationToken cancellationToken)
    {
        if (response.StatusCode != HttpStatusCode.BadGateway
            || !IsBotApiFileRequest(requestUri)
            || response.Content is null)
        {
            return;
        }

        try
        {
            await response.Content.LoadIntoBufferAsync(MaxInspectedBodyBytes, cancellationToken);
        }
        catch (HttpRequestException)
        {
            // The body exceeds the error-envelope bound - it is not a CDN marker, so the response is
            // left untouched and stays a generic (transient) 502.
            return;
        }

        var payload = await response.Content.ReadAsStringAsync(cancellationToken);

        if (payload.Contains("CDN", StringComparison.OrdinalIgnoreCase))
        {
            response.Headers.TryAddWithoutValidation(NonRetryableHeader, NonRetryableCdnValue);
        }
    }

    /// <summary>
    /// Returns the error_code of a Bot API error envelope, or null when the body is not an error.
    /// </summary>
    private static int? ReadErrorCode(string payload)
    {
        if (payload.Length == 0
            || !payload.Contains("\"error_code\"", StringComparison.Ordinal)
            || !payload.Contains("false", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var json = JObject.Parse(payload);

            if (json["ok"]?.Value<bool>() == false && json["error_code"]?.Type == JTokenType.Integer)
            {
                return json["error_code"]!.Value<int>();
            }
        }
        catch (JsonException)
        {
            // Not a Bot API envelope (or a malformed one) - the response is returned untouched.
        }

        return null;
    }

    /// <summary>
    /// Redacts the bot token from a request URI so it never appears in logs (REQ-21).
    /// The token sits in the path segment /bot{token}/… and is replaced by "botId:***".
    /// </summary>
    private static Uri? MaskBotToken(Uri? uri)
    {
        if (uri is null)
        {
            return null;
        }

        var builder = new UriBuilder(uri);

        var segments = builder.Path.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment.StartsWith("bot", StringComparison.OrdinalIgnoreCase))
            {
                var token = segment[3..];
                var colon = token.IndexOf(':');
                segments[i] = colon > 0 ? "bot" + token[..colon] + ":***" : "bot***";
                break;
            }
        }

        builder.Path = string.Join('/', segments);
        return builder.Uri;
    }
}
