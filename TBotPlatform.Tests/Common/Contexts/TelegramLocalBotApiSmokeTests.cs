#nullable enable
using ComposableAsync;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IO;
using Moq;
using NUnit.Framework;
using TBotPlatform.Common.Contexts;
using TBotPlatform.Common.Handlers;
using TBotPlatform.Contracts.Abstractions.Contexts;
using TBotPlatform.Contracts.Bots.Config;
using TBotPlatform.Contracts.Statistics;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;

namespace TBotPlatform.Tests.Common.Contexts;

/// <summary>
/// Smoke tests against a real self-hosted Bot API server (tg-ws-proxy).
/// <para>
/// They are opt-in and never run by a plain `dotnet test`: every test is ignored unless the
/// environment variables below are set. This keeps the default suite offline and deterministic
/// while still giving a reproducible way to verify the integration against the real gateway.
/// </para>
/// <para>
/// Environment variables:
/// <list type="bullet">
/// <item><c>TBOT_LOCAL_BOT_API_URL</c> — base address of the gateway.</item>
/// <item><c>TBOT_LOCAL_BOT_API_TOKEN</c> — the bot token in the full <c>&lt;botId&gt;:&lt;secret&gt;</c> form.</item>
/// <item><c>TBOT_LOCAL_BOT_API_ID</c> / <c>TBOT_LOCAL_BOT_API_HASH</c> — api_id/api_hash from my.telegram.org (first login only).</item>
/// <item><c>TBOT_LOCAL_BOT_API_WEB_TOKEN</c> — optional bearer token of the gateway service (<c>webApiToken</c>); when set, every request carries <c>Authorization: Bearer …</c>.</item>
/// </list>
/// </para>
/// </summary>
[TestFixture]
[Category(LiveCategory)]
public class TelegramLocalBotApiSmokeTests
{
    private const string LiveCategory = "LiveLocalBotApi";

    private const string BaseUrlVariable = "TBOT_LOCAL_BOT_API_URL";
    private const string TokenVariable = "TBOT_LOCAL_BOT_API_TOKEN";
    private const string ApiIdVariable = "TBOT_LOCAL_BOT_API_ID";
    private const string ApiHashVariable = "TBOT_LOCAL_BOT_API_HASH";
    private const string WebTokenVariable = "TBOT_LOCAL_BOT_API_WEB_TOKEN";

    /// <summary>
    /// A syntactically valid token of a bot that can never have a session on the gateway,
    /// so the first-login branch (REQ-07) is reached deterministically.
    /// </summary>
    private const string BotWithoutSessionToken = "9999999999:AAaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Test]
    public async Task SendRequest_WhenApiIdAndApiHashMissing_ReportsLoginRequiredWithoutRetry()
    {
        var baseUrl = RequireBaseUrl();
        var transport = new CountingHandler(new HttpClientHandler());

        await using var context = CreateContext(baseUrl, BotWithoutSessionToken, apiId: null, apiHash: null, transport, new CapturingLogger<TelegramHttpHandler>());

        var exception = await Assert.ThrowsAsync<ApiRequestException>(
            async () => await context.SendRequest(new GetMeRequest(), CancellationToken.None)
            );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.ErrorCode, Is.EqualTo(401), "the gateway answers 401 while the bot has no auth key (REQ-07)");
            Assert.That(exception.Message, Does.Contain("X-Telegram-Api-Id"), "the gateway names the missing headers in the description");
            Assert.That(transport.CallCount, Is.EqualTo(1), "without api_id/api_hash there is nothing to retry with, so the request must not be repeated (REQ-08, REQ-13)");
        }
    }

    [Test]
    public async Task SendRequest_WithApiIdAndApiHash_LogsInAndReturnsBot()
    {
        var baseUrl = RequireBaseUrl();
        var (token, apiId, apiHash) = RequireCredentials();
        var transport = new CountingHandler(new HttpClientHandler());

        await using var context = CreateContext(baseUrl, token, apiId, apiHash, transport, new CapturingLogger<TelegramHttpHandler>());

        var me = await context.SendRequest(new GetMeRequest(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(me.IsBot, Is.True);
            Assert.That(me.Id, Is.EqualTo(BotIdOf(token)), "the gateway must return the bot the token belongs to");
        }
    }

    [Test]
    public async Task SendRequest_LongPollingGetUpdates_ReturnsWithoutWebhook()
    {
        var baseUrl = RequireBaseUrl();
        var (token, apiId, apiHash) = RequireCredentials();

        await using var context = CreateContext(baseUrl, token, apiId, apiHash, new CountingHandler(new HttpClientHandler()), new CapturingLogger<TelegramHttpHandler>());

        var updates = await context.SendRequest(new GetUpdatesRequest { Limit = 1, Timeout = 2 }, CancellationToken.None);

        Assert.That(updates, Is.Not.Null, "long polling over getUpdates must answer even when there is nothing to deliver (REQ-14)");
    }

    [Test]
    public async Task SendRequest_WithTokenInUrl_NeverWritesTheSecretIntoLogs()
    {
        var baseUrl = RequireBaseUrl();
        var (token, apiId, apiHash) = RequireCredentials();
        var logger = new CapturingLogger<TelegramHttpHandler>();

        await using var context = CreateContext(baseUrl, token, apiId, apiHash, new CountingHandler(new HttpClientHandler()), logger);

        await context.SendRequest(new GetMeRequest(), CancellationToken.None);

        var secret = token[(token.IndexOf(':') + 1)..];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.Messages, Is.Not.Empty, "the request must be logged at all, otherwise this test proves nothing");
            Assert.That(logger.Messages.Any(x => x.Contains(secret, StringComparison.Ordinal)), Is.False, "the bot secret must never reach the log (REQ-21)");
            Assert.That(logger.Messages.Any(x => x.Contains(":***", StringComparison.Ordinal)), Is.True, "the token in the request URI must be masked as <botId>:*** (REQ-21)");
        }
    }

    [Test]
    public async Task SendRequest_AgainstLiveGateway_FailsFastWithoutClientSideRetryLoop()
    {
        var baseUrl = RequireBaseUrl();
        var (token, apiId, apiHash) = RequireCredentials();
        var transport = new CountingHandler(new HttpClientHandler());

        await using var context = CreateContext(baseUrl, token, apiId, apiHash, transport, new CapturingLogger<TelegramHttpHandler>());

        var started = DateTime.UtcNow;
        RequestException? failure = null;

        try
        {
            await context.SendRequest(new GetMeRequest(), CancellationToken.None);
        }
        catch (RequestException exception)
        {
            // The host may be degraded (502 on the login branch, 429 rate limit, or silence); the
            // client contract must still hold: a typed Telegram.Bot error, bounded wait, no repeats.
            failure = exception;
        }

        var elapsed = DateTime.UtcNow - started;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(45)), "the request must not hang the old 100 s: the gateway-mode HTTP timeout is poll(30)+margin(5)=35 s, so even a silent gateway fails fast (REQ-TB-06/23)");
            Assert.That(transport.CallCount, Is.LessThanOrEqualTo(2), "at most one transparent re-login may happen; no 401/502 retry loop (REQ-08/REQ-13/REQ-TB-09)");
            Assert.That(context.Timeout, Is.EqualTo(TimeSpan.FromSeconds(35)), "with a configured gateway and no RequestTimeout the HTTP timeout must be default poll (30) + margin (5) (REQ-TB-06/23)");

            if (failure is ApiRequestException apiFailure)
            {
                Assert.That(apiFailure.ErrorCode, Is.EqualTo(502).Or.EqualTo(401).Or.EqualTo(429), "a degraded gateway must surface a typed Bot API error (observed: 502 'Internal bot gateway error' / 401 login required / 429 rate limited)");
            }
            else if (failure is not null)
            {
                Assert.That(failure!.Message, Does.Contain("timed out"), "a silent gateway must surface the bounded client timeout");
            }
        }
    }

    [Test]
    public async Task SendRequest_AgainstLiveGateway_MasksTokenInLogsEvenWhenGatewayFails()
    {
        var baseUrl = RequireBaseUrl();
        var (token, apiId, apiHash) = RequireCredentials();
        var logger = new CapturingLogger<TelegramHttpHandler>();

        await using var context = CreateContext(baseUrl, token, apiId, apiHash, new CountingHandler(new HttpClientHandler()), logger);

        try
        {
            await context.SendRequest(new GetMeRequest(), CancellationToken.None);
        }
        catch (RequestException)
        {
            // A gateway-side failure (502/401/429 or bounded timeout) must not weaken the logging
            // guarantees (REQ-21).
        }

        var secret = token[(token.IndexOf(':') + 1)..];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.Messages, Is.Not.Empty, "the request and its outcome must be logged");
            Assert.That(logger.Messages.Any(x => x.Contains(secret, StringComparison.Ordinal)), Is.False, "the bot secret must never reach the log (REQ-21)");
            Assert.That(logger.Messages.Any(x => x.Contains(token, StringComparison.Ordinal)), Is.False, "the full token must never reach the log (REQ-21)");
            Assert.That(logger.Messages.Any(x => x.Contains(":***", StringComparison.Ordinal)), Is.True, "the request URI must be masked as <botId>:*** (REQ-21)");
            Assert.That(logger.Messages.Any(x => x.Contains($"bot{BotIdOf(token)}:***", StringComparison.Ordinal)), Is.True, "the request URI must keep only the numeric bot id (REQ-21)");
        }
    }

    [Test]
    public async Task SendRequest_WithUnknownBotToken_ReportsGatewayErrorWithoutClientRetry()
    {
        var baseUrl = RequireBaseUrl();
        var (_, apiId, apiHash) = RequireCredentials();
        var transport = new CountingHandler(new HttpClientHandler());

        await using var context = CreateContext(baseUrl, BotWithoutSessionToken, apiId, apiHash, transport, new CapturingLogger<TelegramHttpHandler>());

        var started = DateTime.UtcNow;
        RequestException? failure = null;

        try
        {
            await context.SendRequest(new GetMeRequest(), CancellationToken.None);
        }
        catch (RequestException exception)
        {
            failure = exception;
        }

        var elapsed = DateTime.UtcNow - started;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Is.Not.Null, "an unknown bot token must fail against the gateway");
            Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(45)), "the gateway must answer an unknown bot within the bounded 35 s client timeout - no 100 s hang (REQ-TB-06/23)");
            Assert.That(transport.CallCount, Is.LessThanOrEqualTo(2), "at most one re-login may happen; no unbounded retries (REQ-13/REQ-TB-09)");

            if (failure is ApiRequestException apiFailure)
            {
                Assert.That(apiFailure.ErrorCode, Is.EqualTo(400).Or.EqualTo(401).Or.EqualTo(502).Or.EqualTo(429), "the gateway error code must reach the caller (observed: 400 ACCESS_TOKEN_INVALID / 502 gateway error / 429 rate limited)");
            }
            else
            {
                Assert.That(failure!.Message, Does.Contain("timed out"), "a silent gateway must surface the bounded client timeout");
            }
        }
    }

    /// <summary>
    /// Gateway-mode client invariants that do not need a successful login: the real gateway address
    /// and real credentials are used, but the transport answers locally, so the gateway's login
    /// branch (which is in flood-wait) is never called.
    /// </summary>
    [Test]
    public async Task SendRequest_WithGatewayAddress_KeepsClientInvariantsWithoutTouchingTheLoginBranch()
    {
        var baseUrl = RequireBaseUrl();
        var (token, apiId, apiHash) = RequireCredentials();
        var logger = new CapturingLogger<TelegramHttpHandler>();
        var recorder = new RecordingHandler();

        await using var context = CreateContext(baseUrl, token, apiId, apiHash, recorder, logger);

        var updates = await context.SendRequest(new GetUpdatesRequest { Limit = 1, Timeout = 120 }, CancellationToken.None);

        var body = recorder.LastBody ?? string.Empty;
        var secret = token[(token.IndexOf(':') + 1)..];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Timeout, Is.EqualTo(TimeSpan.FromSeconds(35)), "gateway mode must set the HTTP timeout to the default poll hold (30 s) plus the 5 s margin (REQ-TB-06/23)");
            Assert.That(updates, Is.Not.Null, "the local transport must answer with a valid Bot API envelope");
            Assert.That(ReadWireTimeout(body), Is.InRange(1, 60), "getUpdates.timeout on the wire must stay inside the gateway range [1..60] (REQ-TB-06/23)");
            Assert.That(ReadWireTimeout(body), Is.EqualTo(30), "without RequestTimeout the resolved default poll hold is 30 s (REQ-TB-06/23)");
            Assert.That(recorder.LastHeaders.ContainsKey("X-Telegram-Api-Id"), Is.True, "gateway mode must attach X-Telegram-Api-Id (REQ-07)");
            Assert.That(recorder.LastHeaders.ContainsKey("X-Telegram-Api-Hash"), Is.True, "gateway mode must attach X-Telegram-Api-Hash (REQ-07)");
            Assert.That(logger.Messages, Is.Not.Empty, "the request must be logged");
            Assert.That(logger.Messages.Any(x => x.Contains(secret, StringComparison.Ordinal)), Is.False, "the bot secret must never reach the log (REQ-21)");
            Assert.That(logger.Messages.Any(x => x.Contains($"bot{BotIdOf(token)}:***", StringComparison.Ordinal)), Is.True, "the request URI must be masked as bot<botId>:*** (REQ-21)");
        }
    }

    /// <summary>
    /// Reads the getUpdates <c>timeout</c> value out of the serialized request body.
    /// </summary>
    private static int ReadWireTimeout(string body)
    {
        const string marker = "\"timeout\":";
        var markerIndex = body.IndexOf(marker, StringComparison.Ordinal);

        if (markerIndex < 0)
        {
            return -1;
        }

        var start = markerIndex + marker.Length;
        var end = start;

        while (end < body.Length && char.IsDigit(body[end]))
        {
            end++;
        }

        return end == start ? -1 : int.Parse(body[start..end]);
    }

    private static TelegramContext CreateContext(
        string baseUrl,
        string token,
        string? apiId,
        string? apiHash,
        HttpMessageHandler transport,
        ILogger<TelegramHttpHandler> logger
        )
    {
        var setting = new TBotSetting
        {
            BotName = "live-smoke",
            Token = token,
            Proxy = new TBotSettingProxy
            {
                Url = baseUrl,
                ApiId = apiId,
                ApiHash = apiHash,
                // Optional: the gateway's webApiToken, honoured when the environment provides it.
                WebApiToken = ReadEnvironment(WebTokenVariable),
            },
        };

        // Mirrors the production chain: TelegramContext -> TelegramHttpHandler -> transport.
        var handler = new TelegramHttpHandler(logger, NullDispatcher.Instance, setting)
        {
            InnerHandler = transport,
        };

        var log = new Mock<ITelegramContextLog>();

        log
            .Setup(x => x.HandleLog(It.IsAny<TelegramContextFullLogMessage>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        log
            .Setup(x => x.HandleErrorLog(It.IsAny<TelegramContextFullLogMessage>(), It.IsAny<Exception>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        log
            .Setup(x => x.HandleEnqueueLog(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        return new(new HttpClient(handler), setting, log.Object, NullLogger<TelegramContext>.Instance, new RecyclableMemoryStreamManager());
    }

    private static string RequireBaseUrl()
    {
        var baseUrl = ReadEnvironment(BaseUrlVariable);

        if (baseUrl is null)
        {
            Assert.Ignore($"set {BaseUrlVariable} to run the live Bot API smoke tests");
        }

        return baseUrl!;
    }

    private static (string Token, string ApiId, string ApiHash) RequireCredentials()
    {
        var token = ReadEnvironment(TokenVariable);
        var apiId = ReadEnvironment(ApiIdVariable);
        var apiHash = ReadEnvironment(ApiHashVariable);

        if (token is null || apiId is null || apiHash is null)
        {
            Assert.Ignore($"set {TokenVariable}, {ApiIdVariable} and {ApiHashVariable} to run the live Bot API smoke tests");
        }

        return (token!, apiId!, apiHash!);
    }

    private static string? ReadEnvironment(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);

        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static long BotIdOf(string token) => long.Parse(token[..token.IndexOf(':')]);

    /// <summary>
    /// Counts the requests that reached the transport, i.e. the attempts the client really made.
    /// </summary>
    /// <summary>
    /// A transport that answers locally and records what the client put on the wire, so
    /// gateway-mode invariants can be checked without calling the gateway's login branch.
    /// </summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string? LastBody { get; private set; }

        public Dictionary<string, string> LastHeaders { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            foreach (var header in request.Headers)
            {
                LastHeaders[header.Key] = string.Join(",", header.Value);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":[]}", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class CountingHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;

            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
            )
            => Messages.Add(formatter(state, exception));
    }
}
