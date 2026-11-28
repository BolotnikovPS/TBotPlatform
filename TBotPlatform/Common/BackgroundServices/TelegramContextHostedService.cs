using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TBotPlatform.Common.BackgroundServices.Base;
using TBotPlatform.Common.Handlers;
using TBotPlatform.Contracts.Abstractions.Contexts;
using TBotPlatform.Contracts.Abstractions.Handlers;
using TBotPlatform.Contracts.Bots.Config;
using TBotPlatform.Extension;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types.Enums;

namespace TBotPlatform.Common.BackgroundServices;

internal class TelegramContextHostedService(
    ILogger<TelegramContextHostedService> logger,
    List<string> bots,
    IServiceProvider services,
    ITelegramUpdateProcessor updateProcessor
    ) : BackgroundServiceBase<TelegramContextHostedService>
{
    private const int UpdatesLimitMin = 1;
    private const int UpdatesLimitMax = 100;

    /// <summary>
    /// Update types requested from the gateway when <see cref="TBotSettingUpdatePolicy.Type"/> is not
    /// configured (P1-5, REQ-TB-21): exactly the four types the local Bot API gateway supports, so the
    /// <c>allowed_updates</c> field of the outgoing <c>getUpdates</c> is deterministic instead of
    /// relying on the gateway default "all types". Substituted only while a gateway address is
    /// configured (review finding F1); see <see cref="ResolveAllowedUpdates"/>.
    /// </summary>
    private static readonly UpdateType[] DefaultAllowedUpdates =
    [
        UpdateType.Message,
        UpdateType.CallbackQuery,
        UpdateType.InlineQuery,
        UpdateType.ChosenInlineResult,
    ];

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var taskList = bots.Select(bot => Task.Factory.StartNew(
            () => ExecuteBotSafe(bot, stoppingToken),
            stoppingToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
            ).Unwrap());

        return Task.WhenAll(taskList);
    }

    private async Task ExecuteBotSafe(string bot, CancellationToken cancellationToken)
    {
        // A bot that fails on startup (GetMe), during webhook setup or on the long-polling loop is restarted
        // with an exponential backoff instead of stopping forever: the host keeps running while one bot is down.
        for (var attempt = 0; !cancellationToken.IsCancellationRequested; attempt++)
        {
            try
            {
                await ExecuteBot(bot, cancellationToken);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Expected termination due to service shutdown.
                return;
            }
            catch (ApiRequestException ex) when (ex.ErrorCode is 400 or 401 or 403 or 404 or 501)
            {
                // Permanent Telegram API errors (invalid token, unknown method, gateway method not
                // implemented — P2-3, REQ-13/REQ-TB-16): restarting will not help. 429 stays transient
                // on purpose (REQ-TB-34): a startup rate limit is honoured by the bounded backoff retry
                // below instead of stopping the bot.
                logger.LogError(ex, "Бот {bot} остановлен: Telegram API вернул постоянную ошибку {errorCode}", bot, ex.ErrorCode);
                return;
            }
            catch (ArgumentException ex)
            {
                // P1-2 (REQ-TB-03): a permanent configuration/validation error (for example a gateway
                // address with a path, rejected by TelegramContext.ResolveBaseUrl) surfaces as
                // ArgumentException while the TelegramContext is resolved; restarting will not help.
                logger.LogError(ex, "Бот {bot} остановлен из-за ошибки конфигурации (некорректный адрес шлюза или параметр)", bot);
                return;
            }
            catch (InvalidOperationException ex)
            {
                // DI misconfiguration (for example, the bot is not registered): restarting will not help.
                logger.LogError(ex, "Бот {bot} остановлен из-за ошибки конфигурации", bot);
                return;
            }
            catch (Exception ex)
            {
                var delay = Backoff.GetDelay(attempt + 1);

                logger.LogError(
                    ex,
                    "Бот {bot} остановлен из-за необработанного исключения. Перезапуск через {seconds} с. (попытка {attempt})",
                    bot,
                    delay.TotalSeconds,
                    attempt + 1);

                try
                {
                    await Task.Delay(delay, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    private async Task ExecuteBot(string bot, CancellationToken cancellationToken)
    {
        // Scoped services (including keyed ITelegramContext) are resolved from the scope for the bot's lifetime,
        // otherwise they are captured from the root provider (captive dependency).
        await using var botScope = services.CreateAsyncScope();

        var telegramContext = botScope.ServiceProvider.GetRequiredKeyedService<ITelegramContext>(bot);
        var settings = telegramContext.GetBotSetting();

        // P0-2 (REQ-14, REQ-TB-17): the local Bot API gateway (tg-ws-proxy) is long-poll only and
        // rejects setWebhook/deleteWebhook with 400. A bot configured with both a WebhookUrl and a
        // gateway address is a permanent configuration error: it is stopped here without calling any
        // webhook method and without starting long polling.
        if (settings.WebhookUrl.IsNotNull() && IsGatewayAddressConfigured(settings))
        {
            logger.LogError(
                "Бот {bot} остановлен: задан WebhookUrl, но клиент работает через локальный шлюз Bot API ({gateway}), который поддерживает только long polling (REQ-TB-17). Уберите WebhookUrl или адрес шлюза",
                bot,
                GatewayAddress(settings)
                );

            return;
        }

        var me = await telegramContext.GetMe(cancellationToken);

        logger.LogDebug("Запущен бот {name}", me.FirstName);

        if (settings.WebhookUrl.IsNotNull())
        {
            await SetWebhookWithRetry(telegramContext, settings, bot, cancellationToken);

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Expected termination due to service shutdown.
            }
            finally
            {
                await telegramContext.DeleteWebhook(cancellationToken: CancellationToken.None);
                logger.LogDebug("Webhook для бота {bot} удалён", bot);
            }

            return;
        }

        // Updates retrieval is delegated to Telegram.Bot (long polling with correct offset,
        // DropPendingUpdates and typed errors) instead of manual GetUpdates loop.
        var receiverOptions = new ReceiverOptions
        {
            // P1-5 (REQ-TB-21), narrowed by review finding F1: the deterministic default is substituted
            // only while the client talks to the local gateway, where omitting the field would deliver
            // "all types" non-deterministically. Without a gateway the field stays null, so the
            // api.telegram.org behaviour is unchanged. An explicitly configured non-empty list always wins.
            AllowedUpdates = ResolveAllowedUpdates(settings),

            // Telegram Bot API accepts limit only in the range 1..100, otherwise 400 Bad Request.
            Limit = settings.UpdatePolicy?.Capacity is { } capacity
                ? Math.Clamp(capacity, UpdatesLimitMin, UpdatesLimitMax)
                : null,
        };

        var updateHandler = new TelegramUpdateHandler(updateProcessor, bot, logger);

        try
        {
            await telegramContext.ReceiveAsync(updateHandler, receiverOptions, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected termination due to service shutdown.
        }
    }

    /// <summary>
    /// The <c>allowed_updates</c> list for the outgoing <c>getUpdates</c>. An explicitly configured
    /// non-empty <see cref="TBotSettingUpdatePolicy.Type"/> always wins. When it is not configured, the
    /// deterministic default <see cref="DefaultAllowedUpdates"/> is substituted only while the client
    /// talks to a local Bot API gateway (P1-5, REQ-TB-21, narrowed by review finding F1): without a
    /// gateway <c>null</c> is returned, so Telegram.Bot omits the field and api.telegram.org delivers
    /// the same update types as before — a bot with a custom update handler keeps working unchanged.
    /// An empty configured array is treated as "not configured" — with zero entries Telegram.Bot would
    /// send no allowed_updates at all.
    /// </summary>
    private static UpdateType[]? ResolveAllowedUpdates(TBotSetting settings)
    {
        if (settings.UpdatePolicy?.Type is { Length: > 0 } configured)
        {
            return configured;
        }

        return IsGatewayAddressConfigured(settings) ? [.. DefaultAllowedUpdates] : null;
    }

    private async Task SetWebhookWithRetry(ITelegramContext telegramContext, TBotSetting settings, string bot, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        var allowedUpdates = settings.UpdatePolicy?.Type;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await telegramContext.SetWebhook(
                    settings.WebhookUrl!,
                    secretToken: settings.WebhookSecretToken,
                    allowedUpdates: allowedUpdates,
                    cancellationToken: cancellationToken
                    );

                logger.LogDebug("Webhook для бота {bot} установлен: {url}", bot, settings.WebhookUrl);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ApiRequestException ex) when (ex.ErrorCode is 401 or 404)
            {
                // Permanent errors (invalid token, unknown method): retrying will not help.
                logger.LogError(
                    ex,
                    "Не удалось установить webhook для бота {bot}: Telegram API вернул {errorCode}",
                    bot,
                    ex.ErrorCode
                    );

                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                logger.LogWarning(
                    ex,
                    "Не удалось установить webhook для бота {bot} (попытка {attempt}/{maxAttempts}). Повтор через {seconds} c.",
                    bot,
                    attempt,
                    maxAttempts,
                    attempt * 2);

                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Не удалось установить webhook для бота {bot}", bot);
                throw;
            }
        }
    }

    /// <summary>
    /// Whether the client talks to a local Bot API gateway instead of api.telegram.org:
    /// <see cref="TBotSettingProxy.Url"/> is the canonical address, <see cref="TBotSetting.BaseUrl"/>
    /// is the legacy fallback used while the former is empty (mirrors
    /// <c>TelegramContext.ResolveBaseUrl</c>).
    /// </summary>
    private static bool IsGatewayAddressConfigured(TBotSetting settings)
        => !string.IsNullOrWhiteSpace(settings.Proxy?.Url)
           || !string.IsNullOrWhiteSpace(settings.BaseUrl);

    /// <summary>
    /// The effective gateway address for a logged configuration error; call only after
    /// <see cref="IsGatewayAddressConfigured"/> returned <c>true</c>.
    /// </summary>
    private static string GatewayAddress(TBotSetting settings)
        => !string.IsNullOrWhiteSpace(settings.Proxy?.Url)
            ? settings.Proxy!.Url!
            : settings.BaseUrl!;
}
