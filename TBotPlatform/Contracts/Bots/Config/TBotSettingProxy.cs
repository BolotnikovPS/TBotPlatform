#nullable enable

using Newtonsoft.Json;

namespace TBotPlatform.Contracts.Bots.Config;

/// <summary>
/// Settings of a local Bot API gateway (for example tg-ws-proxy): the address of the service and
/// the api_id/api_hash required for the first login of a bot, when the gateway creates the
/// bot's <c>auth_key</c>. Specified through <see cref="TBotSetting.Proxy"/>.
/// </summary>
/// <remarks>
/// When <see cref="Url"/> is set, the client talks to the gateway's own endpoints:
/// <c>{Url}/bot{token}/{method}</c> for methods and <c>{Url}/file/bot{token}/{file_path}</c> for
/// downloads. <see cref="TBotSetting.BaseUrl"/> is kept as a legacy fallback and is used only while
/// <see cref="Url"/> is empty.
/// </remarks>
public class TBotSettingProxy
{
    /// <summary>
    /// Address of the local Bot API gateway service (tg-ws-proxy), for example
    /// Methods are called at <c>{Url}/bot{token}/{method}</c>,
    /// files are downloaded from <c>{Url}/file/bot{token}/{file_path}</c>.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? Url { get; init; }

    /// <summary>
    /// Numeric Telegram API id (from my.telegram.org), sent as the X-Telegram-Api-Id header.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? ApiId { get; init; }

    /// <summary>
    /// Telegram API hash (from my.telegram.org), sent as the X-Telegram-Api-Hash header.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? ApiHash { get; init; }

    /// <summary>
    /// Bearer token of the gateway service, sent as the <c>Authorization: Bearer {token}</c> header.
    /// Mirrors the gateway's own <c>webApiToken</c> setting (see the gateway's <c>docs/web-api.md</c>).
    /// </summary>
    /// <remarks>
    /// Optional. The header is attached only while a gateway address is configured
    /// (<see cref="Url"/>, or the legacy <see cref="TBotSetting.BaseUrl"/>), so the token is never
    /// sent to <c>https://api.telegram.org</c>. The gateway does not require it on <c>/bot*</c>
    /// routes yet, but attaching it keeps the integration working if the service starts protecting
    /// those routes, and it is required by the gateway's own <c>/api/*</c> surface.
    /// </remarks>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? WebApiToken { get; init; }
}
