#nullable enable
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IO;
using Moq;
using NUnit.Framework;
using TBotPlatform.Common.Contexts;
using TBotPlatform.Contracts.Abstractions.Contexts;
using TBotPlatform.Contracts.Bots.Config;
using TBotPlatform.Contracts.Bots.Constant;
using TBotPlatform.Contracts.Statistics;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;

namespace TBotPlatform.Tests.Common.Contexts;

/// <summary>
/// Tests applying Telegram.Bot settings (TelegramBotClientOptions) and the overridden
/// SendRequest: ProtectContent, verbose logging, and file downloading.
/// </summary>
[TestFixture]
public class TelegramContextTests
{
    private const string Token = "123456:TEST_TOKEN";

    private const string MessageResponseJson = """
        {"ok":true,"result":{"message_id":10,"date":1700000000,"chat":{"id":42,"type":"private"},"text":"hello"}}
        """;

    private const string GetFileResponseJson = """
        {"ok":true,"result":{"file_id":"AgAD","file_unique_id":"unique","file_size":4,"file_path":"photos/file_1.jpg"}}
        """;

    [Test]
    public async Task SendRequest_WhenProtectContentAndVerboseLogEnabled_SetsFlagAndWritesFullLog()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var log = CreateLogMock();

        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            ProtectContent = true,
            VerboseLog = true,
        };

        await using var context = CreateContext(handler, setting, log.Object);

        var request = new SendMessageRequest
        {
            ChatId = 42,
            Text = "hello",
        };

        var message = await context.SendRequest(request, CancellationToken.None);

        Assert.That(message.MessageId, Is.EqualTo(10));
        Assert.That(request.ProtectContent, Is.True, "ProtectContent должен проставляться в запрос");
        Assert.That(handler.RequestBodies.Single(), Does.Contain("protect_content"));

        log.Verify(
            x => x.HandleLog(
                It.Is<TelegramContextFullLogMessage>(m =>
                    m.Request!.ChatId == 42
                    && m.Request.OperationType == "sendMessage"
                    && m.Request.MessageBody["Text"] == "hello"
                    ),
                It.IsAny<CancellationToken>()
                ),
            Times.Once
            );
    }

    [Test]
    public async Task SendRequest_WhenProtectContentDisabled_DoesNotTouchRequest()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        var request = new SendMessageRequest
        {
            ChatId = 42,
            Text = "hello",
        };

        await context.SendRequest(request, CancellationToken.None);

        Assert.That(request.ProtectContent, Is.False);
        Assert.That(handler.RequestBodies.Single(), Does.Not.Contain("protect_content"));
    }

    [Test]
    public async Task SendRequest_WhenApiIdAndApiHashProvided_InjectsAuthHeaders()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { ApiId = "12345", ApiHash = "abc123def456" },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        var requestHeaders = handler.LastRequestHeaders;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(requestHeaders.TryGetValues(DefaultHeadersConstant.ApiId, out var apiId), Is.True);
            Assert.That(apiId!.Single(), Is.EqualTo("12345"));
            Assert.That(requestHeaders.TryGetValues(DefaultHeadersConstant.ApiHash, out var apiHash), Is.True);
            Assert.That(apiHash!.Single(), Is.EqualTo("abc123def456"));
        }
    }

    [Test]
    public async Task SendRequest_WhenApiIdAndApiHashNotProvided_DoesNotInjectAuthHeaders()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);

        await using var context = CreateContext(handler, new TBotSetting { BotName = "bot", Token = Token }, CreateLogMock().Object);

        await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        Assert.That(handler.LastRequestHeaders.Contains(DefaultHeadersConstant.ApiId), Is.False);
        Assert.That(handler.LastRequestHeaders.Contains(DefaultHeadersConstant.ApiHash), Is.False);
    }

    [Test]
    public async Task SendRequest_WhenGatewayTokenProvided_SendsBearerAuthorization()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081", WebApiToken = "secret-web-token" },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        var requestHeaders = handler.LastRequestHeaders;
        Assert.That(requestHeaders.TryGetValues(DefaultHeadersConstant.Authorization, out var authorization), Is.True);
        Assert.That(authorization!.Single(), Is.EqualTo("Bearer secret-web-token"));
    }

    [Test]
    public async Task DownloadFileData_WhenGatewayTokenProvided_SendsBearerAuthorization()
    {
        var payload = new byte[] { 1, 2, 3, 4 };
        var handler = new FileStubHttpMessageHandler(payload, GetFileResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081", WebApiToken = "secret-web-token" },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.DownloadFileData("AgAD", CancellationToken.None);

        // The last request is the file download, issued by Telegram.Bot outside SendRequest, so the
        // header must still be present (it lives on the default request headers, not per request).
        var downloadHeaders = handler.RequestHeaders.Last();
        Assert.That(downloadHeaders.TryGetValues(DefaultHeadersConstant.Authorization, out var authorization), Is.True);
        Assert.That(authorization!.Single(), Is.EqualTo("Bearer secret-web-token"));
    }

    [Test]
    public async Task SendRequest_WhenGatewayTokenProvidedWithoutGatewayUrl_DoesNotSendAuthorization()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            // A token without an address must not leak to api.telegram.org.
            Proxy = new TBotSettingProxy { WebApiToken = "secret-web-token" },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        Assert.That(handler.LastRequestHeaders.Contains(DefaultHeadersConstant.Authorization), Is.False);
    }

    [Test]
    public async Task SendRequest_WhenGatewayTokenNotProvided_DoesNotSendAuthorization()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081" },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        Assert.That(handler.LastRequestHeaders.Contains(DefaultHeadersConstant.Authorization), Is.False);
    }

    [Test]
    public void Constructor_WhenLegacyBaseUrlProvided_AppliesClientOptions()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            BaseUrl = "http://localhost:8081",
            RequestTimeout = TimeSpan.FromSeconds(42),
        };

        using var httpClient = new HttpClient(handler);

        var context = CreateContext(httpClient, setting, CreateLogMock().Object);

        Assert.That(context.BotId, Is.EqualTo(123456));
        Assert.That(context.LocalBotServer, Is.True);
        Assert.That(
            context.Timeout,
            Is.EqualTo(TimeSpan.FromSeconds(47)),
            "с шлюзом HTTP-таймаут получает запас 5 с поверх long-poll таймаута 42 с, чтобы long-poll не обрывался на границе (P0-1)"
            );
    }

    /// <summary>
    /// P0-1 (REQ-TB-06/23). Telegram.Bot derives <c>getUpdates.timeout</c> from
    /// <c>botClient.Timeout</c>, and <c>botClient.Timeout</c> is a pass-through to
    /// <c>HttpClient.Timeout</c>, so both values are the same by construction. The client therefore
    /// separates them: the wire timeout stays inside the gateway range [1..60] s (30 s by default)
    /// while the HTTP timeout keeps a margin above it.
    /// </summary>
    [Test]
    public async Task SendRequest_GetUpdates_WhenGatewayWithoutRequestTimeout_SendsDefaultTimeoutInRange()
    {
        var handler = new StubHttpMessageHandler("""{"ok":true,"result":[]}""");
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081" },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new GetUpdatesRequest(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                context.Timeout,
                Is.EqualTo(TimeSpan.FromSeconds(35)),
                "HTTP-таймаут получает запас 5 с поверх рекомендуемого long-poll таймаута 30 с"
                );
            Assert.That(
                ReadJsonInt(handler.RequestBodies.Single(), "timeout"),
                Is.EqualTo(30),
                "getUpdates несёт рекомендуемый long-poll таймаут 30 с вместо клиентского дефолта HttpClient 100 с (REQ-TB-06)"
                );
        }
    }

    [Test]
    public async Task SendRequest_GetUpdates_WhenRequestTimeoutWithinRange_SendsItVerbatim()
    {
        var handler = new StubHttpMessageHandler("""{"ok":true,"result":[]}""");
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081" },
            RequestTimeout = TimeSpan.FromSeconds(42),
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new GetUpdatesRequest(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Timeout, Is.EqualTo(TimeSpan.FromSeconds(47)), "42 с long-poll + 5 с запаса HTTP");
            Assert.That(
                ReadJsonInt(handler.RequestBodies.Single(), "timeout"),
                Is.EqualTo(42),
                "конфигурируемый таймаут внутри диапазона шлюза отправляется как есть (REQ-TB-23)"
                );
        }
    }

    [Test]
    public async Task SendRequest_GetUpdates_WhenRequestTimeoutOutOfRange_ClampsAndLogsWarning()
    {
        var handler = new StubHttpMessageHandler("""{"ok":true,"result":[]}""");
        var logger = new Mock<ILogger<TelegramContext>>();
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081" },
            RequestTimeout = TimeSpan.FromSeconds(120),
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object, logger.Object);

        await context.SendRequest(new GetUpdatesRequest(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Timeout, Is.EqualTo(TimeSpan.FromSeconds(65)), "60 с клампнутого long-poll + 5 с запаса HTTP");
            Assert.That(
                ReadJsonInt(handler.RequestBodies.Single(), "timeout"),
                Is.EqualTo(60),
                "значение вне диапазона шлюза клампится до 60 с (REQ-TB-23)"
                );
        }

        logger.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()
                ),
            Times.Once,
            "при клампе значения вне диапазона должно быть предупреждение в логе (P0-1)"
            );
    }

    [Test]
    public async Task SendRequest_GetUpdates_WhenRequestTimeoutBelowRange_ClampsToMinimum()
    {
        var handler = new StubHttpMessageHandler("""{"ok":true,"result":[]}""");
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081" },
            RequestTimeout = TimeSpan.Zero,
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new GetUpdatesRequest(), CancellationToken.None);

        Assert.That(
            ReadJsonInt(handler.RequestBodies.Single(), "timeout"),
            Is.EqualTo(1),
            "нулевой таймаут клампится до минимума шлюза 1 с (REQ-TB-23)"
            );
    }

    /// <summary>
    /// Without a local gateway the behaviour for api.telegram.org must not change: the HTTP timeout
    /// stays at the HttpClient default (100 s) and the getUpdates timeout is sent exactly as the
    /// package requested it.
    /// </summary>
    [Test]
    public async Task SendRequest_GetUpdates_WithoutGateway_KeepsCallerTimeoutUnchanged()
    {
        var handler = new StubHttpMessageHandler("""{"ok":true,"result":[]}""");
        var setting = new TBotSetting { BotName = "bot", Token = Token };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new GetUpdatesRequest { Timeout = 100 }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                context.Timeout,
                Is.EqualTo(TimeSpan.FromSeconds(100)),
                "без шлюза остаётся клиентский дефолт HttpClient 100 с"
                );
            Assert.That(
                ReadJsonInt(handler.RequestBodies.Single(), "timeout"),
                Is.EqualTo(100),
                "без шлюза таймаут из запроса не подменяется"
                );
        }
    }

    /// <summary>
    /// The gateway address belongs to <see cref="TBotSettingProxy.Url"/>, and methods must be sent
    /// to the gateway's own endpoint <c>{Url}/bot{token}/{method}</c>.
    /// </summary>
    [Test]
    public async Task SendRequest_WhenProxyUrlProvided_TargetsGatewayMethodEndpoint()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081" },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        var uri = handler.RequestUris.Single();

        Assert.That(context.LocalBotServer, Is.True, "Proxy.Url must switch the client to the local gateway");
        Assert.That(uri.AbsolutePath, Is.EqualTo($"/bot{Token}/sendMessage"), "methods must go to the gateway endpoint /bot{token}/{method}");
        Assert.That(uri.Host, Is.EqualTo("localhost"));
        Assert.That(uri.Port, Is.EqualTo(8081));
    }

    /// <summary>
    /// File downloads must use the gateway's own endpoint <c>{Url}/file/bot{token}/{file_path}</c>.
    /// </summary>
    [Test]
    public async Task DownloadFileData_WhenProxyUrlProvided_TargetsGatewayFileEndpoint()
    {
        var payload = new byte[] { 1, 2, 3, 4 };
        var handler = new FileStubHttpMessageHandler(payload, GetFileResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081" },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        var result = await context.DownloadFileData("AgAD", CancellationToken.None);

        var downloadUri = handler.RequestUris.Last();

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(downloadUri.AbsolutePath, Is.EqualTo($"/file/bot{Token}/photos/file_1.jpg"), "downloads must go to the gateway endpoint /file/bot{token}/{file_path}");
    }

    /// <summary>
    /// A trailing slash in the gateway address must not produce a doubled path separator.
    /// </summary>
    [Test]
    public async Task SendRequest_WhenProxyUrlHasTrailingSlash_DoesNotDoubleTheSeparator()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081/" },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        Assert.That(handler.RequestUris.Single().AbsolutePath, Is.EqualTo($"/bot{Token}/sendMessage"));
    }

    /// <summary>
    /// <see cref="TBotSettingProxy.Url"/> is the canonical gateway address; the legacy
    /// <see cref="TBotSetting.BaseUrl"/> is only a fallback.
    /// </summary>
    [Test]
    public async Task SendRequest_WhenProxyUrlAndBaseUrlProvided_PrefersProxyUrl()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            BaseUrl = "http://legacy.local:9999",
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081" },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        var uri = handler.RequestUris.Single();

        Assert.That(uri.Host, Is.EqualTo("localhost"), "Proxy.Url takes precedence over the legacy BaseUrl");
        Assert.That(uri.Port, Is.EqualTo(8081));
    }

    [Test]
    public async Task DownloadFileData_WhenFileExists_ReturnsContentAndMetadata()
    {
        var payload = new byte[] { 1, 2, 3, 4 };
        var handler = new FileStubHttpMessageHandler(payload, GetFileResponseJson);

        await using var context = CreateContext(handler, new TBotSetting { BotName = "bot", Token = Token }, CreateLogMock().Object);

        var result = await context.DownloadFileData("AgAD", CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value!.Bytes, Is.EqualTo(payload));
        Assert.That(result.Value!.Name, Is.EqualTo("photos/file_1.jpg"));
        Assert.That(result.Value!.Size, Is.EqualTo(4));
    }

    [Test]
    public async Task DownloadFileData_WhenTelegramReturnsError_ReturnsFailureInsteadOfThrowing()
    {
        var handler = new StubHttpMessageHandler(
            """{"ok":false,"error_code":400,"description":"Bad Request: invalid file_id"}""",
            HttpStatusCode.BadRequest
            );

        await using var context = CreateContext(handler, new TBotSetting { BotName = "bot", Token = Token }, CreateLogMock().Object);

        var result = await context.DownloadFileData("AgAD", CancellationToken.None);

        Assert.That(result.IsSuccess, Is.False);
        Assert.That(result.Error, Is.Not.Null);
        Assert.That(result.Error!.Description, Does.Contain("invalid file_id"), "the server reason must survive (REQ-17)");
    }

    [Test]
    public async Task DisposeAsync_ReportsElapsedTimeOfAllRequests()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var log = CreateLogMock();

        var context = CreateContext(handler, new TBotSetting { BotName = "bot", Token = Token }, log.Object);

        await context.SendRequest(new SendMessageRequest { ChatId = 1, Text = "one" }, CancellationToken.None);
        await context.SendRequest(new SendMessageRequest { ChatId = 1, Text = "two" }, CancellationToken.None);

        await context.DisposeAsync();

        log.Verify(
            x => x.HandleEnqueueLog(2, It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Once
            );
    }

    /// <summary>
    /// P1-1 (REQ-TB-04): useTestEnvironment adds the /test suffix that the local Bot API gateway does
    /// not serve, so the combination is rejected as a permanent configuration error before any request
    /// could target a .../bot{token}/test/... endpoint.
    /// </summary>
    [Test]
    public void Constructor_WhenGatewayConfiguredAndUseTestEnvironment_ThrowsInvalidOperationException()
    {
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            UseTestEnvironment = true,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081" },
        };

        using var httpClient = new HttpClient(new StubHttpMessageHandler(MessageResponseJson));

        var exception = Assert.Throws<InvalidOperationException>(
            () => new TelegramContext(httpClient, setting, CreateLogMock().Object, NullLogger<TelegramContext>.Instance, new RecyclableMemoryStreamManager())
            );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception, Is.Not.Null);
            Assert.That(exception!.Message, Does.Contain("UseTestEnvironment"), "ошибка должна называть несовместимую опцию (REQ-TB-04)");
            Assert.That(exception.Message, Does.Contain("/test"), "ошибка должна объяснять суффикс /test (REQ-TB-04)");
        }
    }

    /// <summary>
    /// P1-1 (REQ-TB-04): without a gateway useTestEnvironment stays allowed and routes to the official
    /// test environment (.../bot{token}/test/{method}) — never to a local gateway.
    /// </summary>
    [Test]
    public async Task SendRequest_WhenUseTestEnvironmentWithoutGateway_GoesToApiTelegramTestEndpoint()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var setting = new TBotSetting { BotName = "bot", Token = Token, UseTestEnvironment = true };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        Assert.That(
            handler.RequestUris.Single().AbsolutePath,
            Is.EqualTo($"/bot{Token}/test/sendMessage"),
            "без шлюза /test — штатный путь тестового окружения api.telegram.org (REQ-TB-04)"
            );
    }

    /// <summary>
    /// P1-2 (REQ-TB-03): the package's ExtractBaseUrl silently drops any path/query/fragment of the
    /// base URL, so the client must reject a non-bare-authority address loudly instead of "quietly"
    /// talking to the wrong endpoint.
    /// </summary>
    [TestCase("http://localhost:8081/v1")]
    [TestCase("http://localhost:8081/v1/")]
    [TestCase("http://localhost:8081/?a=1")]
    [TestCase("http://localhost:8081/#frag")]
    [TestCase("ftp://localhost:8081")]
    [TestCase("localhost:8081")]
    public void Constructor_WhenProxyUrlIsNotBareAuthority_ThrowsArgumentException(string url)
    {
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = url },
        };

        using var httpClient = new HttpClient(new StubHttpMessageHandler(MessageResponseJson));

        var exception = Assert.Throws<ArgumentException>(
            () => new TelegramContext(httpClient, setting, CreateLogMock().Object, NullLogger<TelegramContext>.Instance, new RecyclableMemoryStreamManager())
            );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception, Is.Not.Null);
            Assert.That(exception!.Message, Does.Contain(url), "ошибка должна называть отвергнутый адрес (REQ-TB-03)");
            Assert.That(exception.Message, Does.Contain("REQ-TB-03"));
        }
    }

    [Test]
    public void Constructor_WhenLegacyBaseUrlContainsPath_ThrowsArgumentException()
    {
        var setting = new TBotSetting { BotName = "bot", Token = Token, BaseUrl = "http://localhost:8081/v1" };

        using var httpClient = new HttpClient(new StubHttpMessageHandler(MessageResponseJson));

        var exception = Assert.Throws<ArgumentException>(
            () => new TelegramContext(httpClient, setting, CreateLogMock().Object, NullLogger<TelegramContext>.Instance, new RecyclableMemoryStreamManager())
            );

        Assert.That(exception!.Message, Does.Contain("http://localhost:8081/v1"));
    }

    /// <summary>
    /// P1-2 (REQ-TB-03): a bare authority with or without trailing slash and with either http(s)
    /// scheme is accepted and used for the gateway endpoints.
    /// </summary>
    [TestCase("http://localhost:8081")]
    [TestCase("http://localhost:8081/")]
    [TestCase("https://gateway.example")]
    public async Task SendRequest_WhenProxyUrlIsBareAuthority_Works(string url)
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = url },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        Assert.That(handler.RequestUris.Single().AbsolutePath, Is.EqualTo($"/bot{Token}/sendMessage"));
    }

    /// <summary>
    /// P1-4 (REQ-TB-07): the api_id/api_hash headers must be present on the file download too — the
    /// gateway requires them for the first login and the download is issued by Telegram.Bot outside
    /// SendRequest, so the headers live on the default request headers.
    /// </summary>
    [Test]
    public async Task DownloadFileData_WhenApiIdAndApiHashProvided_SendsAuthHeadersOnFileDownload()
    {
        var payload = new byte[] { 1, 2, 3, 4 };
        var handler = new FileStubHttpMessageHandler(payload, GetFileResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081", ApiId = "12345", ApiHash = "abc123def456" },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.DownloadFileData("AgAD", CancellationToken.None);

        // The last request is the file download; its headers come from the default request headers
        // (which also cover getFile and every method), so api_id/api_hash must be present.
        var downloadHeaders = handler.RequestHeaders.Last();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(downloadHeaders.TryGetValues(DefaultHeadersConstant.ApiId, out var apiId), Is.True, "X-Telegram-Api-Id должен присутствовать и на файловом GET (REQ-TB-07, P1-4)");
            Assert.That(apiId!.Single(), Is.EqualTo("12345"));
            Assert.That(downloadHeaders.TryGetValues(DefaultHeadersConstant.ApiHash, out var apiHash), Is.True, "X-Telegram-Api-Hash должен присутствовать и на файловом GET (REQ-TB-07, P1-4)");
            Assert.That(apiHash!.Single(), Is.EqualTo("abc123def456"));
        }
    }

    /// <summary>
    /// P1-4 (REQ-TB-07): the api_id/api_hash on the default request headers and the OnMakingApiRequest
    /// hook must not duplicate the header — HttpClient does not merge a default header already present
    /// on the request message, so each request carries exactly one value.
    /// </summary>
    [Test]
    public async Task SendRequest_WhenGatewayConfigured_ApiHeadersNotDuplicated()
    {
        var handler = new StubHttpMessageHandler(MessageResponseJson);
        var setting = new TBotSetting
        {
            BotName = "bot",
            Token = Token,
            Proxy = new TBotSettingProxy { Url = "http://localhost:8081", ApiId = "12345", ApiHash = "abc123def456" },
        };

        await using var context = CreateContext(handler, setting, CreateLogMock().Object);

        await context.SendRequest(new SendMessageRequest { ChatId = 42, Text = "hello" }, CancellationToken.None);

        var requestHeaders = handler.LastRequestHeaders;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(requestHeaders.TryGetValues(DefaultHeadersConstant.ApiId, out var apiId), Is.True);
            Assert.That(apiId!.Single(), Is.EqualTo("12345"), "заголовок не должен задваиваться (P1-4)");
            Assert.That(requestHeaders.TryGetValues(DefaultHeadersConstant.ApiHash, out var apiHash), Is.True);
            Assert.That(apiHash!.Single(), Is.EqualTo("abc123def456"));
        }
    }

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

    private static TelegramContext CreateContext(HttpMessageHandler handler, TBotSetting setting, ITelegramContextLog log, ILogger<TelegramContext>? logger = null)
        => CreateContext(new HttpClient(handler), setting, log, logger);

    private static TelegramContext CreateContext(HttpClient httpClient, TBotSetting setting, ITelegramContextLog log, ILogger<TelegramContext>? logger = null)
        => new(httpClient, setting, log, logger ?? NullLogger<TelegramContext>.Instance, new RecyclableMemoryStreamManager());

    /// <summary>
    /// Reads an integer property from a serialized Bot API request body (snake_case).
    /// </summary>
    private static int ReadJsonInt(string json, string property)
    {
        using var document = JsonDocument.Parse(json);

        return document.RootElement.GetProperty(property).GetInt32();
    }

    /// <summary>
    /// Returns a preset response for any request and records the request body.
    /// </summary>
    private sealed class StubHttpMessageHandler(string responseJson, HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];

        public List<Uri> RequestUris { get; } = [];

        public System.Net.Http.Headers.HttpRequestHeaders LastRequestHeaders { get; private set; } = null!;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestHeaders = request.Headers;
            RequestUris.Add(request.RequestUri!);

            if (request.Content is not null)
            {
                RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>
    /// Responds with getFile metadata and with the file content for downloads.
    /// </summary>
    private sealed class FileStubHttpMessageHandler(byte[] fileBytes, string getFileResponseJson) : HttpMessageHandler
    {
        public List<Uri> RequestUris { get; } = [];

        public List<System.Net.Http.Headers.HttpRequestHeaders> RequestHeaders { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!);
            RequestHeaders.Add(request.Headers);

            var isGetFileRequest = request.RequestUri!.AbsolutePath.EndsWith("/getFile", StringComparison.Ordinal);

            var response = isGetFileRequest
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(getFileResponseJson, Encoding.UTF8, "application/json"),
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(fileBytes),
                };

            return Task.FromResult(response);
        }
    }
}
