namespace TBotPlatform.Contracts.Bots.Constant;

public static class DefaultHeadersConstant
{
    public const string ContextOperation = "X-CONTEXT-OPERATION";

    /// <summary>Header carrying the numeric Telegram API id for the first login (auth_key creation) of a local Bot API server.</summary>
    public const string ApiId = "X-Telegram-Api-Id";

    /// <summary>Header carrying the Telegram API hash for the first login of a local Bot API server.</summary>
    public const string ApiHash = "X-Telegram-Api-Hash";

    /// <summary>Header carrying the bearer token of the gateway service (<c>Bearer {token}</c>).</summary>
    public const string Authorization = "Authorization";

    /// <summary>Authentication scheme of the <see cref="Authorization"/> header used by the gateway service.</summary>
    public const string BearerScheme = "Bearer";
}
