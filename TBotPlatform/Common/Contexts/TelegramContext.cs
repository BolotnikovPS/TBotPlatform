#nullable enable

using Microsoft.Extensions.Logging;
using Microsoft.IO;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using TBotPlatform.Contracts.Abstractions.Contexts;
using TBotPlatform.Contracts.Bots.Config;
using TBotPlatform.Contracts.Bots.Constant;
using TBotPlatform.Contracts.Bots.FileDatas;
using TBotPlatform.Contracts.Statistics;
using TBotPlatform.Extension;
using TBotPlatform.Results;
using TBotPlatform.Results.Abstractions;
using Telegram.Bot;
using Telegram.Bot.Args;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;

namespace TBotPlatform.Common.Contexts;

internal class TelegramContext : TelegramBotClient, ITelegramContext, IAsyncDisposable
{
    private static readonly string[] ExcludedLogProperties = ["HttpMethod", "MethodName", "IsWebhookResponse", "ChatId"];

    /// <summary>
    /// HTTP error code of "login required": returned by a local Bot API server (tg-ws-proxy) when the
    /// auth_key is missing or was invalidated.
    /// </summary>
    private const int ErrorCodeUnauthorized = 401;

    /// <summary>
    /// Number of retries after a 401. The server drops the invalid session, so one retry is enough
    /// to perform a fresh login (REQ-08).
    /// </summary>
    private const int MaxReLoginAttempts = 1;

    /// <summary>
    /// "Request Entity Too Large": the file does not fit into <c>botApi.maxFileCacheBytes</c> (413).
    /// </summary>
    private const int ErrorCodeFileCacheOverflow = 413;

    /// <summary>
    /// The <c>file_path</c> marker is unknown: the local Bot API server evicted or expired it (404).
    /// </summary>
    private const int ErrorCodeFileNotFound = 404;

    /// <summary>
    /// "Bot transport error": the local Bot API server cannot reach Telegram right now (502).
    /// </summary>
    private const int ErrorCodeTransportError = 502;

    /// <summary>
    /// Recommended long-poll hold (the getUpdates <c>timeout</c> parameter) used for a configured
    /// local Bot API gateway when <see cref="TBotSetting.RequestTimeout"/> is not set. The official
    /// Bot API recommends 25-30 seconds, and the gateway accepts the value in [0..60] (REQ-TB-06).
    /// </summary>
    private const double DefaultLongPollTimeoutSeconds = 30;

    /// <summary>
    /// Minimum long-poll hold of the local Bot API gateway (REQ-TB-23): the wire value is clamped
    /// into [<see cref="LongPollTimeoutMinSeconds"/>..<see cref="LongPollTimeoutMaxSeconds"/>].
    /// </summary>
    private const double LongPollTimeoutMinSeconds = 1;

    /// <summary>
    /// Maximum long-poll hold accepted by the local Bot API gateway (REQ-TB-23).
    /// </summary>
    private const double LongPollTimeoutMaxSeconds = 60;

    /// <summary>
    /// Extra time added to the HTTP timeout above the long-poll wire timeout. Telegram.Bot derives
    /// <c>getUpdates.timeout</c> from <c>botClient.Timeout</c>, which proxies <c>HttpClient.Timeout</c>
    /// (<c>TelegramBotClient.Timeout</c> is a pass-through to the injected client), so both values
    /// would otherwise be identical and HttpClient could cancel a long-poll exactly when the gateway
    /// is still holding it. The margin keeps the HTTP timeout above the poll hold.
    /// </summary>
    private const double LongPollHttpTimeoutMarginSeconds = 5;

    /// <summary>
    /// Bot API methods the local gateway (tg-ws-proxy tiers 1-4, REQ-TB-15) does not implement and
    /// answers with <c>501 "method is not implemented"</c>. The wrappers in
    /// <c>StateContext.Media.cs</c> (<c>UpdateInlineMarkup</c>), <c>StateContext.PinAndUnPin.cs</c>
    /// (<c>PinChatMessage</c>/<c>UnpinChatMessage</c>/<c>UnpinAllChatMessages</c>) and
    /// <c>StateContext.Queries.cs</c> (<c>AnswerWebAppQuery</c>/<c>AnswerPreCheckoutQuery</c>/
    /// <c>AnswerShippingQuery</c>/<c>SendInvoice</c>) call them, so a diagnostic warning is emitted
    /// before the request leaves the client (P1-3).
    /// </summary>
    private static readonly HashSet<string> MethodsNotSupportedByGateway =
    [
        "editMessageReplyMarkup",
        "pinChatMessage",
        "unpinChatMessage",
        "unpinAllChatMessages",
        "answerWebAppQuery",
        "answerPreCheckoutQuery",
        "answerShippingQuery",
        "sendInvoice",
    ];

    /// <summary>
    /// Wire value of <c>getUpdates.timeout</c>, resolved from <see cref="TBotSetting.RequestTimeout"/>
    /// and clamped into the gateway range. <c>null</c> while no local gateway is configured, so the
    /// timeout requested by Telegram.Bot is left untouched and the behaviour for api.telegram.org
    /// does not change.
    /// </summary>
    private readonly int? _longPollTimeoutSeconds;

    /// <summary>
    /// Whether a local Bot API gateway is configured (<see cref="TBotSettingProxy.Url"/>, or the legacy
    /// <see cref="TBotSetting.BaseUrl"/>). Gateway-only client behaviour (P1-3 diagnostics, P1-4 request
    /// headers, P2-2 upload limit) is driven by this flag.
    /// </summary>
    private readonly bool _gatewayConfigured;

    private readonly ITelegramContextLog _telegramContextLog;
    private readonly TBotSetting _botSetting;
    private readonly ILogger<TelegramContext> _logger;
    private readonly RecyclableMemoryStreamManager _mgr;
    private int _requestCount;
    private long _elapsedMilliseconds;

    private static readonly ConcurrentDictionary<Type, RequestMeta> RequestMetaCache = new();

    private static RequestMeta GetRequestMeta(Type type) => RequestMetaCache.GetOrAdd(type, static t => RequestMeta.Create(t));

    public TelegramContext(
        HttpClient client,
        TBotSetting botSetting,
        ITelegramContextLog telegramContextLog,
        ILogger<TelegramContext> logger,
        RecyclableMemoryStreamManager mgr
        )
        : base(CreateClientOptions(botSetting), client)
    {
        _gatewayConfigured = ResolveBaseUrl(botSetting) is not null;

        if (_gatewayConfigured)
        {
            // P0-1 (REQ-TB-06/23): the gateway accepts getUpdates.timeout only in [1..60] seconds, but
            // Telegram.Bot's polling loop sends request.Timeout = (int)botClient.Timeout.TotalSeconds and
            // botClient.Timeout proxies HttpClient.Timeout - one value drives both the HTTP timeout and
            // the poll hold. The two are separated here: the wire value is the range-validated poll
            // timeout, and the HTTP timeout keeps a margin above it so HttpClient never cancels a
            // long-poll exactly when the gateway is still holding it.
            _longPollTimeoutSeconds = ResolveLongPollTimeoutSeconds(botSetting, logger);
            Timeout = TimeSpan.FromSeconds(_longPollTimeoutSeconds.Value + LongPollHttpTimeoutMarginSeconds);
        }
        else if (botSetting.RequestTimeout is { } requestTimeout)
        {
            // No gateway: RequestTimeout stays the plain HTTP timeout, exactly as before (api.telegram.org).
            Timeout = requestTimeout;
        }

        client.DefaultRequestHeaders.TryAddWithoutValidation(DefaultHeadersConstant.ContextOperation, CurrentOperation.ToString());

        AttachGatewayRequestHeaders(client, botSetting);

        _botSetting = botSetting;
        _telegramContextLog = telegramContextLog;
        _logger = logger;
        _mgr = mgr;

        OnMakingApiRequest += HandleMakingApiRequest;
    }

    /// <summary>
    /// Resolves the getUpdates <c>timeout</c> (seconds) sent to a configured local gateway (P0-1).
    /// When <see cref="TBotSetting.RequestTimeout"/> is not set, the recommended
    /// <see cref="DefaultLongPollTimeoutSeconds"/> is used; a configured value is clamped into the
    /// gateway range [<see cref="LongPollTimeoutMinSeconds"/>..<see cref="LongPollTimeoutMaxSeconds"/>]
    /// and a warning is logged when it had to be adjusted (REQ-TB-06, REQ-TB-23).
    /// </summary>
    private static int ResolveLongPollTimeoutSeconds(TBotSetting botSetting, ILogger<TelegramContext> logger)
    {
        var requestedSeconds = botSetting.RequestTimeout?.TotalSeconds ?? DefaultLongPollTimeoutSeconds;
        var effectiveSeconds = Math.Clamp(requestedSeconds, LongPollTimeoutMinSeconds, LongPollTimeoutMaxSeconds);

        if (Math.Abs(requestedSeconds - effectiveSeconds) > double.Epsilon)
        {
            logger.LogWarning(
                "RequestTimeout {requestedSeconds} с выходит за допустимый для long-poll диапазон [{min}..{max}] с (REQ-TB-06/23) — используется {effectiveSeconds} с",
                requestedSeconds,
                LongPollTimeoutMinSeconds,
                LongPollTimeoutMaxSeconds,
                effectiveSeconds
                );
        }

        return (int)effectiveSeconds;
    }

    /// <summary>
    /// Injects the X-Telegram-Api-Id / X-Telegram-Api-Hash headers required by the local Bot API
    /// gateway (tg-ws-proxy) for the first login (auth_key creation). The headers are harmless on
    /// every request, so they are always attached when configured.
    /// For a configured gateway address the headers already live on
    /// <see cref="HttpClient.DefaultRequestHeaders"/> (see <see cref="AttachGatewayRequestHeaders"/>,
    /// P1-4), which also covers the file download; the event remains a safety net, and HttpClient
    /// does not merge a default header that is already present, so each request carries one value.
    /// </summary>
    private ValueTask HandleMakingApiRequest(ITelegramBotClient client, ApiRequestEventArgs args, CancellationToken cancellationToken)
    {
        if (args.HttpRequestMessage is not { } request)
        {
            return default;
        }

        var headers = request.Headers;
        var apiId = _botSetting.Proxy?.ApiId;
        var apiHash = _botSetting.Proxy?.ApiHash;

        if (!string.IsNullOrWhiteSpace(apiId))
        {
            headers.TryAddWithoutValidation(DefaultHeadersConstant.ApiId, apiId);
        }

        if (!string.IsNullOrWhiteSpace(apiHash))
        {
            headers.TryAddWithoutValidation(DefaultHeadersConstant.ApiHash, apiHash);
        }

        return default;
    }

    /// <summary>
    /// Sends the request and retries it once when a local Bot API server (tg-ws-proxy) answers 401:
    /// the server has already dropped the invalidated session, and the retry carries the
    /// X-Telegram-Api-Id / X-Telegram-Api-Hash headers attached by <see cref="HandleMakingApiRequest"/>,
    /// so the bot logs in again transparently (REQ-08). The retry is bounded, and it only happens when
    /// api_id/api_hash are configured - without them a re-login is impossible, so the error surfaces
    /// as-is instead of looping (REQ-13).
    /// </summary>
    private async Task<TResponse> SendRequestWithReLoginAsync<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await base.SendRequest(request, cancellationToken);
            }
            catch (ApiRequestException exception) when (attempt < MaxReLoginAttempts && IsReLoginRequired(exception))
            {
                // The invalid session was dropped by the server; the next iteration logs in again.
            }
        }
    }

    private bool IsReLoginRequired(ApiRequestException exception)
        => exception.ErrorCode == ErrorCodeUnauthorized
            && !string.IsNullOrWhiteSpace(ResolveBaseUrl(_botSetting))
            && !string.IsNullOrWhiteSpace(_botSetting.Proxy?.ApiId)
            && !string.IsNullOrWhiteSpace(_botSetting.Proxy?.ApiHash);

    /// <summary>
    /// P1-3 (REQ-12/REQ-TB-15): the local gateway implements only the tiers 1-4 method set and answers
    /// 501 to the others. When one of those methods is called through a configured gateway, a diagnostic
    /// warning is logged before the request is sent, so the guaranteed 501 is not mistaken for a bug.
    /// The 501 itself already surfaces as a typed ApiRequestException without retries (REQ-TB-16).
    /// </summary>
    private void WarnWhenMethodIsNotSupportedByGateway(IRequest request)
    {
        if (!_gatewayConfigured
            || request.MethodName is not { } methodName
            || !MethodsNotSupportedByGateway.Contains(methodName))
        {
            return;
        }

        _logger.LogWarning(
            "Метод {method} не реализован локальным шлюзом Bot API (тиры 1-4, REQ-TB-15): шлюз ответит 501 'method is not implemented' без повторных попыток",
            methodName
            );
    }

    /// <summary>
    /// Address of the Bot API the client talks to: the tg-ws-proxy service address from
    /// <see cref="TBotSettingProxy.Url"/> when configured, otherwise the legacy
    /// <see cref="TBotSetting.BaseUrl"/>. A trailing slash is trimmed, because it would produce a
    /// doubled separator in the gateway endpoints (<c>{Url}//bot{token}/{method}</c>).
    /// <c>null</c> means https://api.telegram.org.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The configured address is not a bare authority <c>scheme://host[:port]</c>: the package's
    /// <c>ExtractBaseUrl</c> silently drops any path/query/fragment, which would make the client
    /// "quietly" talk to the wrong endpoint. A prefix path like <c>http://host:8081/v1</c> is
    /// therefore rejected loudly instead (REQ-TB-03).
    /// </exception>
    private static string? ResolveBaseUrl(TBotSetting botSetting)
    {
        var gatewayUrl = botSetting.Proxy?.Url;
        var baseUrl = string.IsNullOrWhiteSpace(gatewayUrl) ? botSetting.BaseUrl : gatewayUrl;

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return null;
        }

        var trimmed = baseUrl.TrimEnd('/');

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.Host.Length == 0
            || uri.AbsolutePath.Length > 1
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0)
        {
            throw new ArgumentException(
                $"Адрес шлюза '{baseUrl}' должен быть голым authority вида scheme://host[:port] (например http://localhost:8081). Путь, query и fragment не поддерживаются и были бы молча отброшены пакетом (REQ-TB-03).",
                nameof(botSetting)
                );
        }

        return trimmed;
    }

    /// <summary>
    /// Attaches the gateway headers to <see cref="HttpClient.DefaultRequestHeaders"/> while a local
    /// Bot API gateway (<see cref="TBotSettingProxy.Url"/>, or the legacy <see cref="TBotSetting.BaseUrl"/>)
    /// is configured:
    /// <list type="bullet">
    /// <item><c>X-Telegram-Api-Id</c>/<c>X-Telegram-Api-Hash</c> — required for the first login (auth_key
    /// creation, REQ-TB-07). The default headers cover <b>every</b> outgoing request, including the
    /// file download <c>{Url}/file/bot{token}/{file_path}</c> that Telegram.Bot issues outside
    /// <c>SendRequest</c>, where the per-request <see cref="HandleMakingApiRequest"/> hook never fires.</item>
    /// <item><c>Authorization: Bearer {token}</c> — the gateway service bearer token
    /// (<see cref="TBotSettingProxy.WebApiToken"/>), when configured.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// Without a configured gateway address nothing is attached, so the api_id/api_hash and the service
    /// token can never leak to <c>https://api.telegram.org</c>. The headers are not duplicated with the
    /// <see cref="HandleMakingApiRequest"/> hook: HttpClient does not merge a default header that is
    /// already present on the request message, so every request still carries exactly one value.
    /// </remarks>
    private static void AttachGatewayRequestHeaders(HttpClient client, TBotSetting botSetting)
    {
        if (ResolveBaseUrl(botSetting) is null)
        {
            return;
        }

        var apiId = botSetting.Proxy?.ApiId;

        if (!string.IsNullOrWhiteSpace(apiId))
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(DefaultHeadersConstant.ApiId, apiId);
        }

        var apiHash = botSetting.Proxy?.ApiHash;

        if (!string.IsNullOrWhiteSpace(apiHash))
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(DefaultHeadersConstant.ApiHash, apiHash);
        }

        var token = botSetting.Proxy?.WebApiToken;

        if (!string.IsNullOrWhiteSpace(token))
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                DefaultHeadersConstant.Authorization,
                $"{DefaultHeadersConstant.BearerScheme} {token}"
                );
        }
    }

    private static TelegramBotClientOptions CreateClientOptions(TBotSetting botSetting)
    {
        if (botSetting.Token.IsNull())
        {
            throw new ArgumentException("Token", nameof(botSetting));
        }

        var baseUrl = ResolveBaseUrl(botSetting);

        // P1-1 (REQ-TB-04): useTestEnvironment adds the /test suffix to every endpoint
        // ({base}/bot{token}/test/{method}), which the local Bot API gateway does not support.
        // The combination is a permanent configuration error: it is rejected here, before any
        // request could go to a .../bot{token}/test/... endpoint.
        if (baseUrl is not null && botSetting.UseTestEnvironment)
        {
            throw new InvalidOperationException(
                "UseTestEnvironment несовместим с локальным шлюзом Bot API: шлюз не поддерживает суффикс /test, и запросы ушли бы на {base}/bot{token}/test/{method} (REQ-TB-04). Уберите UseTestEnvironment или адрес шлюза."
                );
        }

        var options = new TelegramBotClientOptions(botSetting.Token!, baseUrl, botSetting.UseTestEnvironment);

        if (botSetting.RetryCount is { } retryCount)
        {
            options.RetryCount = retryCount;
        }

        if (botSetting.RetryThreshold is { } retryThreshold)
        {
            options.RetryThreshold = retryThreshold;
        }

        return options;
    }

    /// <summary>
    /// Request metadata computed once per type: a fast ProtectContent setter
    /// (a compiled expression instead of reflection on every call) and the properties used for verbose logging.
    /// </summary>
    private sealed class RequestMeta
    {
        private readonly PropertyInfo[] _verboseProperties;

        private RequestMeta(Action<object, bool>? protectContentSetter, PropertyInfo[] verboseProperties)
        {
            ProtectContentSetter = protectContentSetter;
            _verboseProperties = verboseProperties;
        }

        public Action<object, bool>? ProtectContentSetter { get; }

        public Dictionary<string, string?> GetMessageBody(IRequest request)
            => _verboseProperties.ToDictionary(
                property => property.Name,
                property => property.PropertyType != typeof(InputFile) ? property.GetValue(request)?.ToString() : string.Empty
                );

        public static RequestMeta Create(Type type)
        {
            var protectContentProperty = type.GetProperty("ProtectContent");

            var verboseProperties = type
                .GetProperties()
                .Where(z => z.CanRead && z.GetIndexParameters().Length == 0 && z.Name.NotIn(ExcludedLogProperties))
                .ToArray();

            return new RequestMeta(CreateProtectContentSetter(protectContentProperty), verboseProperties);
        }

        private static Action<object, bool>? CreateProtectContentSetter(PropertyInfo? property)
        {
            if (property is null || !property.CanWrite || property.PropertyType != typeof(bool))
            {
                return null;
            }

            var target = Expression.Parameter(typeof(object), "target");
            var value = Expression.Parameter(typeof(bool), "value");

            var body = Expression.Assign(
                Expression.Property(Expression.Convert(target, property.DeclaringType!), property),
                value
                );

            return Expression.Lambda<Action<object, bool>>(body, target, value).Compile();
        }
    }

    public Guid CurrentOperation { get; } = Guid.NewGuid();

    public override async Task<TResponse> SendRequest<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        // P0-1 (REQ-TB-06/23): Telegram.Bot's polling loop overwrites getUpdates.Timeout with
        // (int)botClient.Timeout.TotalSeconds, and botClient.Timeout proxies HttpClient.Timeout, which
        // for a gateway carries the margin above the poll hold. The wire value is therefore restored
        // to the range-validated polling timeout, so getUpdates.timeout always stays in [1..60].
        if (_longPollTimeoutSeconds is { } pollTimeout && request is GetUpdatesRequest getUpdatesRequest)
        {
            getUpdatesRequest.Timeout = pollTimeout;
        }

        WarnWhenMethodIsNotSupportedByGateway(request);

        var requestMeta = GetRequestMeta(request.GetType());

        var chatIdValue = request is IChatTargetable chatTargetable ? chatTargetable.ChatId : null;
        var methodValue = request.MethodName;

        if (_botSetting.ProtectContent && requestMeta.ProtectContentSetter is not null)
        {
            requestMeta.ProtectContentSetter(request, true);
        }

        Dictionary<string, string?> messageBody = [];
        if (_botSetting.VerboseLog)
        {
            messageBody = requestMeta.GetMessageBody(request);
        }

        var fullLogMessage = new TelegramContextFullLogMessage
        {
            Request = new()
            {
                ChatId = chatIdValue?.Identifier ?? 0,
                OperationGuid = CurrentOperation,
                OperationType = methodValue ?? "",
                MessageBody = messageBody,
            },
        };

        var startedAt = Stopwatch.GetTimestamp();

        try
        {
            var result = await SendRequestWithReLoginAsync(request, cancellationToken);

            if (result.IsNotNull())
            {
                fullLogMessage.Result = result;
            }

            await _telegramContextLog.HandleLog(fullLogMessage, cancellationToken);

            return result;
        }
        catch (Exception ex)
        {
            await _telegramContextLog.HandleErrorLog(fullLogMessage, ex, cancellationToken);
            throw;
        }
        finally
        {
            Interlocked.Increment(ref _requestCount);
            Interlocked.Add(ref _elapsedMilliseconds, (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
        }
    }

    public TBotSetting GetBotSetting() => _botSetting;

    public async Task<IResult<FileData?>> DownloadFileData(string fileId, CancellationToken cancellationToken)
    {
        await using var fileStream = _mgr.GetStream();

        try
        {
            // GetInfoAndDownloadFile gets file metadata and writes content to stream immediately.
            var file = await this.GetInfoAndDownloadFile(fileId, fileStream, cancellationToken);

            fileStream.Position = 0;

            var bytes = new byte[fileStream.Length];
            await fileStream.ReadExactlyAsync(bytes, cancellationToken);

            return ResultT<FileData>.Success(new()
            {
                Bytes = bytes,
                Name = file.FilePath!,
                Size = file.FileSize ?? bytes.Length,
                FileId = fileId,
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The file is unavailable (stale file_id, too large size, unsupported CDN file, etc.) -
            // return Failure, as before, so the calling code works with Result instead of an exception,
            // but keep a readable reason instead of an empty description (REQ-17).
            return ResultT<FileData?>.Failure(ErrorResult.NotFound(DescribeDownloadFailure(exception)));
        }
    }

    /// <summary>
    /// Telegram's marker in the error description when the <c>file_reference</c> carried by a
    /// <c>file_id</c> has been rotated by Telegram (REQ-TB-31).
    /// </summary>
    private const string FileReferenceExpiredMarker = "FILE_REFERENCE_EXPIRED";

    /// <summary>
    /// Explains why the two-step download failed, based on the Bot API error code reported by
    /// tg-ws-proxy: <c>413</c> - the file does not fit into <c>botApi.maxFileCacheBytes</c>,
    /// <c>404</c> - the <c>file_path</c> marker is no longer cached, <c>502</c> - the file lives on a
    /// CDN, which the local server cannot stream yet, <c>FILE_REFERENCE_EXPIRED</c> - Telegram rotated
    /// the <c>file_reference</c> and the caller must re-fetch the <c>file_id</c> from a fresh update
    /// instead of resending the dead one forever (REQ-TB-31). Other errors keep the server description.
    /// </summary>
    private static string DescribeDownloadFailure(Exception exception)
    {
        if (exception is not ApiRequestException apiRequestException)
        {
            return exception.Message;
        }

        var description = apiRequestException.Message;

        if (description.Contains(FileReferenceExpiredMarker, StringComparison.OrdinalIgnoreCase))
        {
            return $"Срок file_reference истёк (FILE_REFERENCE_EXPIRED): переполучите file_id из свежего апдейта и повторите скачивание. {description}";
        }

        return apiRequestException.ErrorCode switch
        {
            ErrorCodeFileCacheOverflow => $"File does not fit into the local Bot API cache: {description}",
            ErrorCodeFileNotFound => $"File is no longer cached on the local Bot API server: {description}",
            ErrorCodeTransportError when description.Contains("CDN", StringComparison.OrdinalIgnoreCase)
                => $"CDN-hosted files are not supported by the local Bot API server yet: {description}",
            _ => description,
        };
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            var elapsedMilliseconds = (int)Math.Min(_elapsedMilliseconds, int.MaxValue);

            await _telegramContextLog.HandleEnqueueLog(_requestCount, elapsedMilliseconds, CurrentOperation, CancellationToken.None);
        }
        catch
        {
            // ignored
        }
    }
}