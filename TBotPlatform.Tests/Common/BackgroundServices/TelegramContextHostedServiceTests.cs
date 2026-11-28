#nullable enable
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TBotPlatform.Common.BackgroundServices;
using TBotPlatform.Contracts.Abstractions.Contexts;
using TBotPlatform.Contracts.Abstractions.Handlers;
using TBotPlatform.Contracts.Bots.Config;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace TBotPlatform.Tests.Common.BackgroundServices;

/// <summary>
/// Tests the Telegram context background service without actual network calls: Telegram Bot API calls are replaced
/// with a mock of <see cref="ITelegramContext"/>, long polling and webhook modes, error handling
/// and disposal of the bot scope on shutdown are verified.
/// </summary>
/// <remarks>
/// ExecuteAsync is called directly (via reflection): the Microsoft.Extensions.Hosting.Abstractions
/// package is not referenced by the test project, so the base BackgroundService members are unavailable.
/// </remarks>
[TestFixture]
public class TelegramContextHostedServiceTests
{
    private const string BotName = "context-bot";

    private Mock<ITelegramContext> _telegramContext = null!;
    private Mock<IAsyncDisposable> _telegramContextDisposable = null!;
    private TBotSetting _setting = null!;
    private ServiceProvider _provider = null!;

    [SetUp]
    public void SetUp()
    {
        _setting = CreateSetting();

        _telegramContext = new Mock<ITelegramContext>();
        _telegramContextDisposable = _telegramContext.As<IAsyncDisposable>();

        _telegramContextDisposable
            .Setup(x => x.DisposeAsync())
            .Returns(ValueTask.CompletedTask);

        _telegramContext
            .Setup(x => x.GetBotSetting())
            .Returns(() => _setting);

        _telegramContext
            .Setup(x => x.SendRequest(It.IsAny<GetMeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BotFullInfo { Id = 1, IsBot = true, FirstName = "bot" });

        var services = new ServiceCollection();
        services.AddKeyedScoped<ITelegramContext>(BotName, (_, _) => _telegramContext.Object);
        _provider = services.BuildServiceProvider();
    }

    [TearDown]
    public void TearDown() => _provider.Dispose();

    [Test]
    public async Task ExecuteAsync_WhenBotUsesLongPolling_PollsUpdatesAndStopsOnCancellation()
    {
        var updatesRequested = new TaskCompletionSource();

        _telegramContext
            .Setup(x => x.SendRequest(It.IsAny<GetUpdatesRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => updatesRequested.TrySetResult())
            .Returns<GetUpdatesRequest, CancellationToken>((_, _) => DelayedEmptyUpdates());

        var service = CreateService([BotName]);
        using var cts = new CancellationTokenSource();

        var executeTask = StartExecute(service, cts.Token);

        await updatesRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await CompleteExecuteAsync(executeTask);

        using (Assert.EnterMultipleScope())
        {
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<GetMeRequest>(), It.IsAny<CancellationToken>()), Times.Once);
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<GetUpdatesRequest>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        }

        _telegramContextDisposable.Verify(x => x.DisposeAsync(), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_WhenBotUsesWebhook_SetsWebhookAndDeletesItOnShutdown()
    {
        _setting = CreateSetting(webhookUrl: "https://example.test/hook");

        var webhookSet = new TaskCompletionSource();
        var webhookDeleted = new TaskCompletionSource();

        _telegramContext
            .Setup(x => x.SendRequest(It.IsAny<SetWebhookRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => webhookSet.TrySetResult())
            .ReturnsAsync(true);

        _telegramContext
            .Setup(x => x.SendRequest(It.IsAny<DeleteWebhookRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => webhookDeleted.TrySetResult())
            .ReturnsAsync(true);

        var service = CreateService([BotName]);
        using var cts = new CancellationTokenSource();

        var executeTask = StartExecute(service, cts.Token);

        await webhookSet.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();

        await webhookDeleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await CompleteExecuteAsync(executeTask);

        using (Assert.EnterMultipleScope())
        {
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<SetWebhookRequest>(), It.IsAny<CancellationToken>()), Times.Once);
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<DeleteWebhookRequest>(), It.IsAny<CancellationToken>()), Times.Once);
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<GetUpdatesRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_WhenWebhookUrlAndProxyUrlConfigured_RejectsConfigurationWithoutWebhookCalls()
    {
        // P0-2 (REQ-14, REQ-TB-17): the gateway is long-poll only, so webhook mode must be rejected
        // before any setWebhook/deleteWebhook call and without starting long polling.
        _setting = CreateSetting(webhookUrl: "https://example.test/hook", proxyUrl: "http://localhost:8081");
        var logger = new Mock<ILogger<TelegramContextHostedService>>();

        var service = CreateService([BotName], logger.Object);

        var executeTask = StartExecute(service, CancellationToken.None);
        await CompleteExecuteAsync(executeTask);

        using (Assert.EnterMultipleScope())
        {
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<GetMeRequest>(), It.IsAny<CancellationToken>()), Times.Never);
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<SetWebhookRequest>(), It.IsAny<CancellationToken>()), Times.Never);
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<DeleteWebhookRequest>(), It.IsAny<CancellationToken>()), Times.Never);
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<GetUpdatesRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        logger.Verify(
            x => x.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((value, _) => value!.ToString()!.Contains("WebhookUrl")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()
                ),
            Times.Once,
            "в логе должна быть понятная ошибка конфигурации про WebhookUrl со шлюзом"
            );
    }

    /// <summary>
    /// The legacy <see cref="TBotSetting.BaseUrl"/> is a gateway address too, so the same guard
    /// applies when it is configured instead of <see cref="TBotSettingProxy.Url"/>.
    /// </summary>
    [Test]
    public async Task ExecuteAsync_WhenWebhookUrlAndBaseUrlConfigured_RejectsConfigurationWithoutWebhookCalls()
    {
        _setting = CreateSetting(webhookUrl: "https://example.test/hook", baseUrl: "http://localhost:8081");

        var service = CreateService([BotName]);

        var executeTask = StartExecute(service, CancellationToken.None);
        await CompleteExecuteAsync(executeTask);

        using (Assert.EnterMultipleScope())
        {
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<SetWebhookRequest>(), It.IsAny<CancellationToken>()), Times.Never);
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<DeleteWebhookRequest>(), It.IsAny<CancellationToken>()), Times.Never);
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<GetUpdatesRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_WhenGetMeThrows_LogsErrorAndDoesNotPollUpdates()
    {
        var getMeCalled = new TaskCompletionSource();
        var logger = new Mock<ILogger<TelegramContextHostedService>>();

        _telegramContext
            .Setup(x => x.SendRequest(It.IsAny<GetMeRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => getMeCalled.TrySetResult())
            .ThrowsAsync(new InvalidOperationException("boom"));

        var service = CreateService([BotName], logger.Object);

        var executeTask = StartExecute(service, CancellationToken.None);

        await getMeCalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await CompleteExecuteAsync(executeTask);

        using (Assert.EnterMultipleScope())
        {
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<GetUpdatesRequest>(), It.IsAny<CancellationToken>()), Times.Never);
            logger.Verify(
                x => x.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()
                    ),
                Times.Once
                );
        }

        _telegramContextDisposable.Verify(x => x.DisposeAsync(), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_WhenGetMeFailsTransiently_RestartsBotAndPollsUpdates()
    {
        var getMeFailed = true;
        var updatesRequested = new TaskCompletionSource();

        _telegramContext
            .Setup(x => x.SendRequest(It.IsAny<GetMeRequest>(), It.IsAny<CancellationToken>()))
            .Returns<GetMeRequest, CancellationToken>((_, _) =>
            {
                if (getMeFailed)
                {
                    getMeFailed = false;

                    return Task.FromException<BotFullInfo>(new HttpRequestException("network down"));
                }

                return Task.FromResult(new BotFullInfo { Id = 1, IsBot = true, FirstName = "bot" });
            });

        _telegramContext
            .Setup(x => x.SendRequest(It.IsAny<GetUpdatesRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => updatesRequested.TrySetResult())
            .Returns<GetUpdatesRequest, CancellationToken>((_, _) => DelayedEmptyUpdates());

        var service = CreateService([BotName]);
        using var cts = new CancellationTokenSource();

        var executeTask = StartExecute(service, cts.Token);

        await updatesRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await CompleteExecuteAsync(executeTask);

        using (Assert.EnterMultipleScope())
        {
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<GetMeRequest>(), It.IsAny<CancellationToken>()), Times.AtLeast(2));
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<GetUpdatesRequest>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        }
    }

    [Test]
    public async Task ExecuteAsync_WhenWebhookSetupFailsWithApiError_DoesNotRetryAndCompletes()
    {
        _setting = CreateSetting(webhookUrl: "https://example.test/hook");

        _telegramContext
            .Setup(x => x.SendRequest(It.IsAny<SetWebhookRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ApiRequestException("bad token", 401));

        var service = CreateService([BotName]);

        var executeTask = StartExecute(service, CancellationToken.None);

        await CompleteExecuteAsync(executeTask);

        using (Assert.EnterMultipleScope())
        {
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<SetWebhookRequest>(), It.IsAny<CancellationToken>()), Times.Once);
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<DeleteWebhookRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_WhenBotIsNotRegisteredInDi_CompletesWithoutThrowing()
    {
        var service = CreateService(["unknown-bot"]);

        var executeTask = StartExecute(service, CancellationToken.None);

        await CompleteExecuteAsync(executeTask);

        _telegramContext.Verify(x => x.SendRequest(It.IsAny<GetMeRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task ExecuteAsync_WhenBotListIsEmpty_DoesNotTouchTelegramContext()
    {
        var service = CreateService([]);

        var executeTask = StartExecute(service, CancellationToken.None);

        await CompleteExecuteAsync(executeTask);

        _telegramContext.VerifyNoOtherCalls();
    }

    /// <summary>
    /// P1-5 (REQ-TB-21): while the client talks to a gateway and no update policy is configured, the
    /// outgoing getUpdates must carry the deterministic default list
    /// [Message, CallbackQuery, InlineQuery, ChosenInlineResult] instead of omitting allowed_updates
    /// and relying on the gateway default "all types".
    /// </summary>
    [Test]
    public async Task ExecuteAsync_WhenUpdatePolicyNotConfigured_SendsDefaultAllowedUpdates()
    {
        _setting = CreateSetting(proxyUrl: "http://localhost:8081");

        var captured = CaptureGetUpdatesRequests(out var updatesRequested);

        var service = CreateService([BotName]);
        using var cts = new CancellationTokenSource();

        var executeTask = StartExecute(service, cts.Token);

        await updatesRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await CompleteExecuteAsync(executeTask);

        Assert.That(
            captured[0].AllowedUpdates,
            Is.EqualTo(new[] { UpdateType.Message, UpdateType.CallbackQuery, UpdateType.InlineQuery, UpdateType.ChosenInlineResult }),
            "пустой UpdatePolicy должен давать детерминированный список из 4 типов (REQ-TB-21)"
            );
    }

    /// <summary>
    /// P1-5 (REQ-TB-21): an explicitly configured non-empty list is preserved as-is, and it is sent
    /// even without a gateway — the F1 narrowing only affects the implicit default.
    /// </summary>
    [Test]
    public async Task ExecuteAsync_WhenUpdatePolicyConfigured_SendsConfiguredAllowedUpdates()
    {
        _setting.UpdatePolicy = new TBotSettingUpdatePolicy { Type = [UpdateType.Message] };

        var captured = CaptureGetUpdatesRequests(out var updatesRequested);

        var service = CreateService([BotName]);
        using var cts = new CancellationTokenSource();

        var executeTask = StartExecute(service, cts.Token);

        await updatesRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await CompleteExecuteAsync(executeTask);

        Assert.That(captured[0].AllowedUpdates, Is.EqualTo(new[] { UpdateType.Message }));
    }

    /// <summary>
    /// F1 (medium), narrows P1-5: without a gateway address the implicit deterministic default must not
    /// be substituted — the field stays unset, so api.telegram.org keeps delivering every update type it
    /// did before t11 (a bot with a custom update handler is not silently restricted).
    /// </summary>
    [Test]
    public async Task ExecuteAsync_WhenUpdatePolicyNotConfiguredWithoutGateway_OmitsAllowedUpdates()
    {
        var captured = CaptureGetUpdatesRequests(out var updatesRequested);

        var service = CreateService([BotName]);
        using var cts = new CancellationTokenSource();

        var executeTask = StartExecute(service, cts.Token);

        await updatesRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await CompleteExecuteAsync(executeTask);

        Assert.That(
            captured[0].AllowedUpdates,
            Is.Null,
            "без шлюза allowed_updates не должен подставляться по умолчанию (F1: прежнее поведение api.telegram.org)"
            );
    }

    /// <summary>
    /// F1: the legacy <see cref="TBotSetting.BaseUrl"/> is a gateway address too (see
    /// <c>TelegramContext.ResolveBaseUrl</c>), so the deterministic default still applies when it is
    /// configured instead of <see cref="TBotSettingProxy.Url"/>.
    /// </summary>
    [Test]
    public async Task ExecuteAsync_WhenUpdatePolicyNotConfiguredWithLegacyBaseUrl_SendsDefaultAllowedUpdates()
    {
        _setting = CreateSetting(baseUrl: "http://localhost:8081");

        var captured = CaptureGetUpdatesRequests(out var updatesRequested);

        var service = CreateService([BotName]);
        using var cts = new CancellationTokenSource();

        var executeTask = StartExecute(service, cts.Token);

        await updatesRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await CompleteExecuteAsync(executeTask);

        Assert.That(
            captured[0].AllowedUpdates,
            Is.EqualTo(new[] { UpdateType.Message, UpdateType.CallbackQuery, UpdateType.InlineQuery, UpdateType.ChosenInlineResult }),
            "BaseUrl — тоже адрес шлюза, дефолт должен применяться"
            );
    }

    /// <summary>
    /// P1-5 (REQ-TB-21): an empty configured array is treated as "not configured" — with zero entries
    /// Telegram.Bot would send no allowed_updates at all, so the default list must be applied while a
    /// gateway is configured.
    /// </summary>
    [Test]
    public async Task ExecuteAsync_WhenUpdatePolicyEmpty_SendsDefaultAllowedUpdates()
    {
        _setting = CreateSetting(proxyUrl: "http://localhost:8081");
        _setting.UpdatePolicy = new TBotSettingUpdatePolicy { Type = [] };

        var captured = CaptureGetUpdatesRequests(out var updatesRequested);

        var service = CreateService([BotName]);
        using var cts = new CancellationTokenSource();

        var executeTask = StartExecute(service, cts.Token);

        await updatesRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await CompleteExecuteAsync(executeTask);

        Assert.That(
            captured[0].AllowedUpdates,
            Is.EqualTo(new[] { UpdateType.Message, UpdateType.CallbackQuery, UpdateType.InlineQuery, UpdateType.ChosenInlineResult })
            );
    }

    /// <summary>
    /// P2-3 (REQ-13/REQ-TB-16): a startup 501 (the gateway does not implement the method) is
    /// permanent, so the bot must be stopped instead of being restarted forever with backoff.
    /// </summary>
    [Test]
    public async Task ExecuteAsync_WhenGetMeFailsWith501_StopsBotWithoutRestart()
    {
        var getMeCalls = 0;
        var logger = new Mock<ILogger<TelegramContextHostedService>>();

        _telegramContext
            .Setup(x => x.SendRequest(It.IsAny<GetMeRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref getMeCalls))
            .ThrowsAsync(new ApiRequestException("method 'getMe' is not implemented", 501));

        var service = CreateService([BotName], logger.Object);

        var executeTask = StartExecute(service, CancellationToken.None);
        await CompleteExecuteAsync(executeTask);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(getMeCalls, Is.EqualTo(1), "стартовый 501 — постоянная ошибка, рестарт не нужен (P2-3, REQ-TB-16)");
            _telegramContext.Verify(x => x.SendRequest(It.IsAny<GetUpdatesRequest>(), It.IsAny<CancellationToken>()), Times.Never);
            logger.Verify(
                x => x.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()
                    ),
                Times.Once
                );
        }
    }

    /// <summary>
    /// P1-2 (REQ-TB-03): an invalid gateway address is rejected by TelegramContext.ResolveBaseUrl as
    /// an ArgumentException while the context is resolved; the bot must stop (configuration error)
    /// instead of restarting forever with backoff.
    /// </summary>
    [Test]
    public async Task ExecuteAsync_WhenContextResolutionThrowsArgumentException_StopsBotWithoutRestart()
    {
        var resolutions = 0;
        var services = new ServiceCollection();
        services.AddKeyedScoped<ITelegramContext>(BotName, (_, _) =>
        {
            Interlocked.Increment(ref resolutions);
            throw new ArgumentException("bad gateway url");
        });

        using var provider = services.BuildServiceProvider();
        var logger = new Mock<ILogger<TelegramContextHostedService>>();

        var service = new TelegramContextHostedService(logger.Object, [BotName], provider, Mock.Of<ITelegramUpdateProcessor>());

        var executeTask = StartExecute(service, CancellationToken.None);
        await CompleteExecuteAsync(executeTask);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolutions, Is.EqualTo(1), "ошибка конфигурации постоянна — рестарт не нужен (P1-2)");
            logger.Verify(
                x => x.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()
                    ),
                Times.Once
                );
        }
    }

    /// <summary>
    /// Records every GetUpdatesRequest the polling loop sends and completes <paramref name="updatesRequested"/>
    /// on the first one.
    /// </summary>
    private List<GetUpdatesRequest> CaptureGetUpdatesRequests(out TaskCompletionSource updatesRequested)
    {
        var captured = new List<GetUpdatesRequest>();
        var requested = new TaskCompletionSource();

        _telegramContext
            .Setup(x => x.SendRequest(It.IsAny<GetUpdatesRequest>(), It.IsAny<CancellationToken>()))
            .Callback((IRequest<Update[]> request, CancellationToken _) =>
            {
                if (request is GetUpdatesRequest getUpdatesRequest)
                {
                    lock (captured)
                    {
                        captured.Add(getUpdatesRequest);
                    }
                }

                requested.TrySetResult();
            })
            .Returns<GetUpdatesRequest, CancellationToken>((_, _) => DelayedEmptyUpdates());

        updatesRequested = requested;

        return captured;
    }

    private TelegramContextHostedService CreateService(
        IEnumerable<string> bots,
        ILogger<TelegramContextHostedService>? logger = null
        )
        => new(
            logger ?? NullLogger<TelegramContextHostedService>.Instance,
            bots.ToList(),
            _provider,
            Mock.Of<ITelegramUpdateProcessor>());

    private static Task StartExecute(TelegramContextHostedService service, CancellationToken cancellationToken)
        => (Task)typeof(TelegramContextHostedService)
                 .GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                 .Invoke(service, [cancellationToken])!;

    /// <summary>
    /// Waits for ExecuteAsync to finish, treating cancellation as the expected way the service stops.
    /// </summary>
    private static async Task CompleteExecuteAsync(Task executeTask)
    {
        try
        {
            await executeTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException)
        {
            // Expected termination due to token cancellation.
        }
    }

    private static async Task<Update[]> DelayedEmptyUpdates()
    {
        // The delay prevents the long polling loop from spinning on empty updates; cancellation is handled by ReceiveAsync.
        await Task.Delay(20, CancellationToken.None);

        return [];
    }

    private static TBotSetting CreateSetting(string? webhookUrl = null, string? proxyUrl = null, string? baseUrl = null) => new()
    {
        BotName = BotName,
        Token = "123:token",
        WebhookUrl = webhookUrl,
        Proxy = proxyUrl is null ? null : new TBotSettingProxy { Url = proxyUrl },
        BaseUrl = baseUrl,
    };
}
