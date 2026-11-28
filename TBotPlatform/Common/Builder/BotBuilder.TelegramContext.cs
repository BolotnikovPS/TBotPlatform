using ComposableAsync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IO;
using Polly;
using Polly.Extensions.Http;
using RateLimiter;
using System.Net;
using TBotPlatform.Common.Contexts;
using TBotPlatform.Common.Handlers;
using TBotPlatform.Contracts.Abstractions.Contexts;
using TBotPlatform.Contracts.Bots.Config;
using TBotPlatform.Contracts.Bots.Constant;
using TBotPlatform.Extension;

namespace TBotPlatform.Common.Builder;

internal partial class BotBuilder
{
    internal void AddBotTelegramContext()
    {
        serviceCollection
           .AddKeyedSingleton(typeof(IDispatcher), botSetting.BotName, (z, s) => GetLimeLimiter(botSetting.HttpPolicy.TelegramRequestMilliSecondInterval))
           .AddKeyedScoped<TelegramHttpHandler>(botSetting.BotName, (z, o) =>
           {
               var loggerFactory = z.GetRequiredService<ILoggerFactory>();

               return new(loggerFactory.CreateLogger<TelegramHttpHandler>(), z.GetRequiredKeyedService<IDispatcher>(botSetting.BotName), botSetting);
           })
           .AddKeyedScoped(typeof(ITelegramContextLog), botSetting.BotName, Log!);

        var policy = GetRetryPolicy(botSetting.HttpPolicy);

        var httpBuilder = serviceCollection.AddHttpClient(botSetting.BotName);

        if (HttpClient.IsNotNull())
        {
            httpBuilder.ConfigureHttpClient(HttpClient!);
        }

        httpBuilder
               .AddPolicyHandler(policy)
               .AddHttpMessageHandler(z => z.GetRequiredKeyedService<TelegramHttpHandler>(botSetting.BotName));

        serviceCollection.AddKeyedScoped<ITelegramContext, TelegramContext>(botSetting.BotName, (z, o) =>
        {
            var httpClientFactory = z.GetRequiredService<IHttpClientFactory>();
            var log = z.GetRequiredKeyedService<ITelegramContextLog>(botSetting.BotName);
            var mgr = z.GetRequiredService<RecyclableMemoryStreamManager>();

            return new(
                httpClientFactory.CreateClient(botSetting.BotName),
                botSetting,
                log,
                z.GetRequiredService<ILogger<TelegramContext>>(),
                mgr
                );
        });
    }

    /// <summary>
    /// Retry policy of the bot's HttpClient: transport errors, 408 and 5xx are transient, plus the
    /// statuses explicitly configured in <see cref="TBotSettingHttpPolicy.BadStatuses"/>; 429 is left
    /// to TelegramBotClient itself, and a CDN-502 produced by a file download is never repeated
    /// (REQ-TB-36/REQ-TB-30, P2-4).
    /// </summary>
    /// <remarks>
    /// Visible to the test project so the CDN-502 unit tests exercise the real policy instead of a copy.
    /// The transient part reproduces <c>HttpPolicyExtensions.HandleTransientHttpError()</c>
    /// (HttpRequestException + 408 + 5xx) with the CDN-502 exclusion added; no Polly timeout policy is
    /// part of this pipeline, so no <c>TimeoutRejectedException</c> can reach the builder.
    /// </remarks>
    internal static AsyncPolicy<HttpResponseMessage> GetRetryPolicy(TBotSettingHttpPolicy httpPolicy)
        => Policy
          .Handle<HttpRequestException>()
          .OrResult<HttpResponseMessage>(response => IsTransientGatewayFailure(httpPolicy, response))
          .WaitAndRetryAsync(
               httpPolicy.RetryCount,
               (attempt, response, _) => GetRetryDelay(httpPolicy, attempt, response),
               (_, _, _, _) => Task.CompletedTask
               );

    /// <summary>
    /// Whether a response is worth retrying: transport-level 408/5xx failures and the explicitly
    /// configured <see cref="TBotSettingHttpPolicy.BadStatuses"/>, except a CDN-502 from a file
    /// download, which is deterministic and cannot succeed on a repeat (REQ-TB-36/REQ-TB-30).
    /// </summary>
    private static bool IsTransientGatewayFailure(TBotSettingHttpPolicy httpPolicy, HttpResponseMessage response)
    {
        if (IsCdnNotSupported(response))
        {
            return false;
        }

        var status = (int)response.StatusCode;

        return status == (int)HttpStatusCode.RequestTimeout
               || status is >= 500 and <= 599
               || IsRetryableStatusCode(httpPolicy, response);
    }

    /// <summary>
    /// The marker set by <see cref="TelegramHttpHandler"/> on a 502 file-download response whose body
    /// names the CDN: the gateway cannot stream CDN files yet, so repeating the request is pointless.
    /// </summary>
    private static bool IsCdnNotSupported(HttpResponseMessage response)
        => response.Headers.TryGetValues(TelegramHttpHandler.NonRetryableHeader, out var values)
           && values.Contains(TelegramHttpHandler.NonRetryableCdnValue, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Delay for one Polly retry. Respects a server-provided <c>Retry-After</c> header verbatim;
    /// otherwise uses exponential backoff with full jitter seeded from <see cref="TBotSettingHttpPolicy.RetryMilliSecondInterval"/>.
    /// </summary>
    private static TimeSpan GetRetryDelay(TBotSettingHttpPolicy httpPolicy, int attempt, DelegateResult<HttpResponseMessage> response)
    {
        if (response.Result?.Headers.RetryAfter?.Delta is { } retryAfter)
        {
            return retryAfter;
        }

        return Backoff.GetDelay(attempt, TimeSpan.FromMilliseconds(httpPolicy.RetryMilliSecondInterval));
    }

    /// <summary>
    /// Additional (non-transient) statuses that Polly retries.
    /// </summary>
    /// <remarks>
    /// 429 (TooManyRequests) is deliberately excluded: TelegramBotClient retries it itself
    /// (TelegramBotClientOptions.RetryCount/RetryThreshold + RetryAfter); otherwise one request
    /// goes to the network RetryCount * RetryCount times.
    /// An empty <see cref="TBotSettingHttpPolicy.BadStatuses"/> means "retry only transient errors":
    /// responses 400/401/403/404 are deterministic, and retrying them is pointless.
    /// </remarks>
    private static bool IsRetryableStatusCode(TBotSettingHttpPolicy httpPolicy, HttpResponseMessage response)
        => response.StatusCode != HttpStatusCode.TooManyRequests
           && httpPolicy.BadStatuses.IsNotNull()
           && ((int)response.StatusCode).In(httpPolicy.BadStatuses!);

    private static TimeLimiter GetLimeLimiter(int telegramRequestMilliSecondInterval)
        => TimeLimiter.GetFromMaxCountByInterval(RateContextConstant.MaxCountIteration, TimeSpan.FromMilliseconds(telegramRequestMilliSecondInterval));
}
