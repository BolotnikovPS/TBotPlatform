#nullable enable
using System.Net;
using System.Text;
using ComposableAsync;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IO;
using Moq;
using NUnit.Framework;
using Polly;
using Polly.Extensions.Http;
using TBotPlatform.Common.Builder;
using TBotPlatform.Common.Contexts;
using TBotPlatform.Common.Handlers;
using TBotPlatform.Contracts.Abstractions.Contexts;
using TBotPlatform.Contracts.Bots.Config;
using TBotPlatform.Contracts.Bots.Constant;
using TBotPlatform.Contracts.Statistics;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types.InlineQueryResults;
using Telegram.Bot.Types.Payments;

namespace TBotPlatform.Tests.Common.Contexts;

/// <summary>
/// Tests for error handling required by the local Bot API server (tg-ws-proxy):
/// 401 means "login required" and is retried with the auth headers (REQ-08),
/// while non-200 responses (413/429) must still be parsed as Bot API errors (REQ-11).
/// </summary>
[TestFixture]
public class TelegramContextErrorHandlingTests
{
    private const string Token = "123456:TEST_TOKEN";

    private const string SuccessJson = """{"ok":true,"result":{"message_id":10,"date":1700000000,"chat":{"id":42,"type":"private"},"text":"hello"}}""";

    private const string LoginRequiredDescription = "X-Telegram-Api-Id and X-Telegram-Api-Hash headers are required for the first request (login)";

    private const string GetFileJson = """{"ok":true,"result":{"file_id":"AgAD","file_unique_id":"unique","file_size":4,"file_path":"photos/file_1.jpg"}}""";

    [Test]
    public async Task SendRequest_WhenServerReturns401_RetriesOnceAndSucceeds()
    {
        // tg-ws-proxy answers HTTP 200 even for Bot API errors, exactly like this sequence.
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, ErrorJson(401, LoginRequiredDescription)),
            (HttpStatusCode.OK, SuccessJson)
            );

        await using var context = CreateContext(handler, LocalServerSetting());

        var message = await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        Assert.That(message.MessageId, Is.EqualTo(10));
        Assert.That(handler.CallCount, Is.EqualTo(2), "клиент должен повторить запрос один раз после 401 (REQ-08)");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.Requests, Has.Count.EqualTo(2));
            Assert.That(handler.Requests.All(x => AuthHeader(x, DefaultHeadersConstant.ApiId) == "12345"), Is.True, "каждый запрос несёт X-Telegram-Api-Id (REQ-07)");
            Assert.That(handler.Requests.All(x => AuthHeader(x, DefaultHeadersConstant.ApiHash) == "abc123def456"), Is.True, "каждый запрос несёт X-Telegram-Api-Hash (REQ-07)");
        }
    }

    [Test]
    public async Task SendRequest_WhenServerReturns200With501_ReportsNotImplementedWithoutRetry()
    {
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, ErrorJson(501, "method 'sendPoll' is not implemented"))
            );

        await using var context = CreateContext(handler, LocalServerSetting());

        var exception = await Assert.ThrowsAsync<ApiRequestException>(
            () => context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None)
            );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.ErrorCode, Is.EqualTo(501));
            Assert.That(exception.Message, Does.Contain("is not implemented"));
            Assert.That(handler.CallCount, Is.EqualTo(1), "неподдерживаемый метод не должен повторяться (REQ-13)");
        }
    }

    [Test]
    public async Task SendRequest_WhenServerReturns200With413_ReportsTooLargeWithoutRetry()
    {
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, ErrorJson(413, "Request Entity Too Large: file is too big"))
            );

        await using var context = CreateContext(handler, LocalServerSetting());

        var exception = await Assert.ThrowsAsync<ApiRequestException>(
            () => context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None)
            );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.ErrorCode, Is.EqualTo(413));
            Assert.That(handler.CallCount, Is.EqualTo(1), "загрузка сверх лимита не должна повторяться (REQ-19)");
        }
    }

    [Test]
    public async Task SendRequest_WhenServerReturns401Twice_ThrowsApiRequestExceptionWithoutInfiniteRetries()
    {
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, ErrorJson(401, LoginRequiredDescription)),
            (HttpStatusCode.OK, ErrorJson(401, LoginRequiredDescription)),
            (HttpStatusCode.OK, SuccessJson)
            );

        await using var context = CreateContext(handler, LocalServerSetting());

        var exception = await Assert.ThrowsAsync<ApiRequestException>(
            () => context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None)
            );

        Assert.That(exception!.ErrorCode, Is.EqualTo(401));
        Assert.That(handler.CallCount, Is.EqualTo(2), "повтор должен быть ограничен одним разом (REQ-13)");
    }

    [Test]
    public async Task SendRequest_When401AndCredentialsMissing_DoesNotRetry()
    {
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, ErrorJson(401, LoginRequiredDescription)),
            (HttpStatusCode.OK, SuccessJson)
            );

        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            BaseUrl = "http://localhost:8081",
        };

        await using var context = CreateContext(handler, setting);

        var exception = await Assert.ThrowsAsync<ApiRequestException>(
            () => context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None)
            );

        Assert.That(exception!.ErrorCode, Is.EqualTo(401));
        Assert.That(handler.CallCount, Is.EqualTo(1), "без api_id/api_hash повторный логин невозможен, повтор не нужен");
    }

    [Test]
    public async Task SendRequest_WhenHttp413WithBotApiErrorBody_ExceptionCarriesServerErrorCode()
    {
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.RequestEntityTooLarge, ErrorJson(413, "Request Entity Too Large: file is too big"))
            );

        await using var context = CreateContext(handler, LocalServerSetting());

        var exception = await Assert.CatchAsync(
            () => context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None)
            );

        Assert.That(exception, Is.Not.Null);
        Assert.That(DescribeError(exception!), Does.Contain("413").Or.Contain("too big"), DescribeError(exception!));
        Assert.That(handler.CallCount, Is.EqualTo(1), "413 не должен повторяться (REQ-19)");
    }

    [Test]
    public async Task SendRequest_WhenHttp429WithBotApiErrorBody_ExceptionCarriesServerErrorCode()
    {
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.TooManyRequests, ErrorJson(429, "Too Many Requests: rate limit exceeded"))
            );

        await using var context = CreateContext(handler, LocalServerSetting(retryCount: 0));

        var exception = await Assert.CatchAsync(
            () => context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None)
            );

        Assert.That(exception, Is.Not.Null);
        Assert.That(DescribeError(exception!), Does.Contain("429").Or.Contain("rate limit"), DescribeError(exception!));
    }

    [Test]
    public async Task SendRequest_WhenServerRateLimits_BacksOffBeforeRetrying()
    {
        // REQ-18: the gateway allows 30 requests per second per bot and answers 429 when exceeded,
        // so the client must wait instead of hammering it again immediately.
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, RateLimitJson(1)),
            (HttpStatusCode.OK, SuccessJson)
            );

        await using var context = CreateContext(handler, LocalServerSetting());

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var message = await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);
        stopwatch.Stop();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(message.MessageId, Is.EqualTo(10));
            Assert.That(handler.CallCount, Is.EqualTo(2), "после 429 запрос повторяется (REQ-18)");
            Assert.That(stopwatch.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(500)), "повтор после 429 не должен выполняться мгновенно (REQ-18)");
        }
    }

    [Test]
    public void HttpPolicy_DefaultRequestInterval_StaysWithinGatewayRateLimit()
    {
        // REQ-18: the gateway's budget is botApi.requestsPerSecondPerToken (30 by default).
        // The client throttles itself, and that throttle must not exceed the budget.
        const int gatewayRequestsPerSecondPerToken = 30;

        var interval = new TBotSetting { BotName = "bot", Token = Token }.HttpPolicy.TelegramRequestMilliSecondInterval;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(interval, Is.GreaterThan(0), "клиент должен ограничивать частоту запросов (REQ-18)");
            Assert.That(1000.0 / interval, Is.LessThanOrEqualTo(gatewayRequestsPerSecondPerToken), "клиентский лимит не должен превышать лимит шлюза (REQ-18)");
        }
    }

    [Test]
    public async Task SendRequest_WhenTransportReports502Twice_RetriesPerPolicyAndSucceeds()
    {
        // REQ-20: the proxy reports a reconnecting Telegram transport as 502, so the transient
        // retry policy must see it as a transient failure after the status alignment and retry
        // a bounded number of times instead of failing the bot session.
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, ErrorJson(502, "Bot transport error")),
            (HttpStatusCode.OK, ErrorJson(502, "Bot transport error")),
            (HttpStatusCode.OK, SuccessJson)
            );

        var setting = LocalServerSetting();

        await using var context = CreateContext(handler, setting, TransientRetryPolicy(setting));

        var message = await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(message.MessageId, Is.EqualTo(10));
            Assert.That(handler.CallCount, Is.EqualTo(3), "502 должен повторяться ограниченно (REQ-20)");
        }
    }

    [Test]
    public async Task DownloadFileData_WhenGetFileReports413_ReturnsFailureWithCacheReason()
    {
        // REQ-17: an oversized file is not cached by the proxy, and the caller must learn why.
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, ErrorJson(413, "Request Entity Too Large: file is too big"))
            );

        await using var context = CreateContext(handler, LocalServerSetting());

        var result = await context.DownloadFileData("AgAD", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Description, Does.Contain("does not fit into the local Bot API cache"), result.Error.Description);
        }
    }

    [Test]
    public async Task DownloadFileData_WhenFileEndpointReturns404_ReturnsFailureWithReason()
    {
        // REQ-17: file_path may be evicted from the proxy cache between getFile and the download.
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, GetFileJson),
            (HttpStatusCode.NotFound, ErrorJson(404, "file not found"))
            );

        await using var context = CreateContext(handler, LocalServerSetting());

        var result = await context.DownloadFileData("AgAD", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Description, Is.Not.Empty, "причина недоступности файла должна быть непустой (REQ-17)");
        }
    }

    /// <summary>
    /// P1-3 (REQ-12/REQ-TB-15): the local gateway implements only tiers 1-4; the wrapper methods
    /// outside them must produce a diagnostic warning before the call and surface the guaranteed 501
    /// as a typed ApiRequestException without retries.
    /// </summary>
    [Test]
    public Task SendRequest_EditMessageReplyMarkup_WhenGateway501_WarnsAndDoesNotRetry()
        => AssertGateway501Async(new EditMessageReplyMarkupRequest { ChatId = 42, MessageId = 1 }, "editMessageReplyMarkup");

    [Test]
    public Task SendRequest_PinChatMessage_WhenGateway501_WarnsAndDoesNotRetry()
        => AssertGateway501Async(new PinChatMessageRequest { ChatId = 42, MessageId = 1 }, "pinChatMessage");

    [Test]
    public Task SendRequest_UnpinChatMessage_WhenGateway501_WarnsAndDoesNotRetry()
        => AssertGateway501Async(new UnpinChatMessageRequest { ChatId = 42 }, "unpinChatMessage");

    [Test]
    public Task SendRequest_UnpinAllChatMessages_WhenGateway501_WarnsAndDoesNotRetry()
        => AssertGateway501Async(new UnpinAllChatMessagesRequest { ChatId = 42 }, "unpinAllChatMessages");

    [Test]
    public Task SendRequest_AnswerWebAppQuery_WhenGateway501_WarnsAndDoesNotRetry()
        => AssertGateway501Async(
            new AnswerWebAppQueryRequest { WebAppQueryId = "w1", Result = new InlineQueryResultArticle("1", "t", new InputTextMessageContent("c")) },
            "answerWebAppQuery");

    [Test]
    public Task SendRequest_AnswerPreCheckoutQuery_WhenGateway501_WarnsAndDoesNotRetry()
        => AssertGateway501Async(new AnswerPreCheckoutQueryRequest { PreCheckoutQueryId = "p1", Ok = true }, "answerPreCheckoutQuery");

    [Test]
    public Task SendRequest_AnswerShippingQuery_WhenGateway501_WarnsAndDoesNotRetry()
        => AssertGateway501Async(new AnswerShippingQueryRequest { ShippingQueryId = "s1", Ok = true }, "answerShippingQuery");

    [Test]
    public Task SendRequest_SendInvoice_WhenGateway501_WarnsAndDoesNotRetry()
        => AssertGateway501Async(
            new SendInvoiceRequest { ChatId = 42, Title = "t", Description = "d", Payload = "p", Currency = "USD", Prices = [new LabeledPrice("t", 100)] },
            "sendInvoice");

    /// <summary>
    /// P1-3 (REQ-TB-15): the diagnostic warning is emitted only while a gateway is configured — for
    /// api.telegram.org the same methods are regular Bot API methods and must not be warned about.
    /// </summary>
    [Test]
    public async Task SendRequest_UnsupportedMethodWithoutGateway_DoesNotWarn()
    {
        var logger = new Mock<ILogger<TelegramContext>>();
        var handler = new SequenceStubHttpMessageHandler((HttpStatusCode.OK, SuccessJson));
        var setting = new TBotSetting { BotName = "bot", Token = Token };

        await using var context = CreateContext(handler, setting, logger: logger.Object);

        await context.SendRequest(new EditMessageReplyMarkupRequest { ChatId = 42, MessageId = 1 }, CancellationToken.None);

        logger.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()
                ),
            Times.Never,
            "без шлюза предупреждение о методе вне тиров не нужно (P1-3)"
            );
    }

    /// <summary>
    /// P2-4 (REQ-TB-36/REQ-TB-30): a 502 on a file download whose body names the CDN is deterministic
    /// (the gateway cannot stream CDN files yet), so the production retry policy must not repeat it:
    /// exactly getFile + one download attempt.
    /// </summary>
    [Test]
    public async Task DownloadFileData_WhenGatewayAnswersCdn502_DoesNotRetryAndReturnsFailure()
    {
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, GetFileJson),
            (HttpStatusCode.BadGateway, ErrorJson(502, "Bad Gateway: CDN file download is not supported yet"))
            );

        var setting = LocalServerSetting();
        var policy = BotBuilder.GetRetryPolicy(setting.HttpPolicy);

        await using var context = CreateContext(handler, setting, new PolicyHttpMessageHandler(policy));

        var result = await context.DownloadFileData("AgAD", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Description, Does.Contain("CDN"), "причина должна указывать на CDN (REQ-TB-30)");
            Assert.That(handler.CallCount, Is.EqualTo(2), "CDN-502 не должен повторяться политикой повторов (P2-4, REQ-TB-36)");
        }
    }

    /// <summary>
    /// P2-4 (REQ-TB-36): the same production policy must still retry a transient (non-CDN) 502 a
    /// bounded number of times — only the CDN bucket is excluded.
    /// </summary>
    [Test]
    public async Task DownloadFileData_WhenGatewayAnswersPlain502_RetriesBoundedTimes()
    {
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, GetFileJson),
            (HttpStatusCode.BadGateway, ErrorJson(502, "Bad Gateway: Bot transport error"))
            );

        var setting = LocalServerSetting();
        setting.HttpPolicy.RetryCount = 3;
        setting.HttpPolicy.RetryMilliSecondInterval = 1; // keep the test fast

        var policy = BotBuilder.GetRetryPolicy(setting.HttpPolicy);

        await using var context = CreateContext(handler, setting, new PolicyHttpMessageHandler(policy));

        var result = await context.DownloadFileData("AgAD", CancellationToken.None);

        Assert.That(
            handler.CallCount,
            Is.EqualTo(2 + setting.HttpPolicy.RetryCount),
            "транзиентный 502 повторяется ограниченно: getFile + 1 первая попытка + RetryCount (REQ-TB-36)"
            );
    }

    /// <summary>
    /// P2-5 (REQ-TB-31): FILE_REFERENCE_EXPIRED means Telegram rotated the file_reference behind the
    /// file_id; the client must not resend the dead id forever and must tell the caller to re-fetch it
    /// from a fresh update.
    /// </summary>
    [Test]
    public async Task DownloadFileData_WhenFileReferenceExpired_ReturnsFailureWithRefreshRecommendation()
    {
        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, ErrorJson(400, "Bad Request: FILE_REFERENCE_EXPIRED"))
            );

        await using var context = CreateContext(handler, LocalServerSetting());

        var result = await context.DownloadFileData("AgAD", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Description, Does.Contain("FILE_REFERENCE_EXPIRED"), "маркер ошибки должен оставаться в причине (REQ-TB-31)");
            Assert.That(result.Error.Description, Does.Contain("переполучите file_id из свежего апдейта"), "должна быть рекомендация переполучить file_id (REQ-TB-31)");
        }
    }

    /// <summary>
    /// P1-3 (REQ-12/REQ-TB-15): for one of the methods outside the gateway tiers, the real client
    /// chain must emit the diagnostic warning, surface the 501 as a typed ApiRequestException and
    /// never repeat the request (CallCount == 1).
    /// </summary>
    private static async Task AssertGateway501Async<TResponse>(IRequest<TResponse> request, string methodName, Mock<ILogger<TelegramContext>>? logger = null)
    {
        logger ??= new Mock<ILogger<TelegramContext>>();

        var handler = new SequenceStubHttpMessageHandler(
            (HttpStatusCode.OK, ErrorJson(501, $"method '{methodName}' is not implemented"))
            );

        await using var context = CreateContext(handler, LocalServerSetting(), logger: logger.Object);

        var exception = await Assert.ThrowsAsync<ApiRequestException>(
            () => context.SendRequest(request, CancellationToken.None)
            );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.ErrorCode, Is.EqualTo(501));
            Assert.That(exception.Message, Does.Contain("not implemented"), "501 должен приходить понятным ApiRequestException (REQ-TB-16)");
            Assert.That(handler.CallCount, Is.EqualTo(1), $"{methodName} вне тиров шлюза не должен повторяться (REQ-TB-16)");
        }

        logger.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((value, _) => value!.ToString()!.Contains(methodName, StringComparison.Ordinal)),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()
                ),
            Times.Once,
            $"перед вызовом {methodName} при заданном шлюзе должно быть диагностическое предупреждение (P1-3)"
            );
    }

    private static string ErrorJson(int errorCode, string description)
        => $$"""{"ok":false,"error_code":{{errorCode}},"description":"{{description}}"}""";

    private static string RateLimitJson(int retryAfterSeconds)
        => $$"""{"ok":false,"error_code":429,"description":"Too Many Requests: retry after {{retryAfterSeconds}}","parameters":{"retry_after":{{retryAfterSeconds}} } }""";

    private static string? AuthHeader(HttpRequestMessage request, string name)
        => request.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static string DescribeError(Exception exception)
        => exception is ApiRequestException api
            ? $"{exception.GetType().Name}(ErrorCode={api.ErrorCode}, Message={api.Message})"
            : $"{exception.GetType().Name}(Message={exception.Message})";

    private static TBotSetting LocalServerSetting(int? retryCount = null) => new()
    {
        BotName = "bot",
        Token = Token,
        Proxy = new TBotSettingProxy
        {
            Url = "http://localhost:8081",
            ApiId = "12345",
            ApiHash = "abc123def456",
        },
        RetryCount = retryCount,
    };

    /// <summary>
    /// Builds the same pipeline as production: TelegramContext -> TelegramHttpHandler -> transport.
    /// The handler is what aligns the HTTP status with the Bot API error envelope, so a test that
    /// wired the context straight to the transport would not exercise the real code path used
    /// against tg-ws-proxy. Every test therefore goes through the full chain.
    /// </summary>
    private static TelegramContext CreateContext(HttpMessageHandler transport, TBotSetting setting, DelegatingHandler? outerHandler = null, ILogger<TelegramContext>? logger = null)
    {
        var handler = new TelegramHttpHandler(NullLogger<TelegramHttpHandler>.Instance, NullDispatcher.Instance, setting)
        {
            InnerHandler = transport,
        };

        HttpMessageHandler head = handler;

        if (outerHandler is not null)
        {
            outerHandler.InnerHandler = handler;
            head = outerHandler;
        }

        return new(new HttpClient(head), setting, CreateLogMock().Object, logger ?? NullLogger<TelegramContext>.Instance, new RecyclableMemoryStreamManager());
    }

    /// <summary>
    /// Mirrors the transient part of the production policy chain: the handler is registered outside
    /// the Telegram handler, so it observes the status after the alignment (REQ-20).
    /// </summary>
    private static DelegatingHandler TransientRetryPolicy(TBotSetting setting)
        => new PolicyHttpMessageHandler(
            HttpPolicyExtensions
                .HandleTransientHttpError()
                .WaitAndRetryAsync(setting.HttpPolicy.RetryCount, _ => TimeSpan.FromMilliseconds(1))
            );

    private static Mock<ITelegramContextLog> CreateLogMock()
    {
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

        return log;
    }

    /// <summary>
    /// Returns the queued responses in order; the last one is repeated when the queue is exhausted.
    /// </summary>
    private sealed class SequenceStubHttpMessageHandler(params (HttpStatusCode Status, string Body)[] responses) : HttpMessageHandler
    {
        private int _callCount;

        public int CallCount => _callCount;

        /// <summary>
        /// Every request that reached the transport, so per-attempt headers can be asserted.
        /// </summary>
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);

            var index = Math.Min(Interlocked.Increment(ref _callCount) - 1, responses.Length - 1);
            var (status, body) = responses[index];

            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };

            if (status == HttpStatusCode.TooManyRequests)
            {
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            }

            return Task.FromResult(response);
        }
    }
}