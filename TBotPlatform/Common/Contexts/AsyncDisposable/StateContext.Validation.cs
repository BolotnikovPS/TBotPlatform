#nullable enable
using TBotPlatform.Contracts.Bots.Config;
using TBotPlatform.Contracts.Bots.Constant;
using TBotPlatform.Contracts.Bots.Exceptions;
using TBotPlatform.Contracts.Bots.FileDatas;
using TBotPlatform.Extension;
using Telegram.Bot.Types;

namespace TBotPlatform.Common.Contexts.AsyncDisposable;

internal partial class StateContext
{
    private void ChatIdValidOrThrow()
    {
        if (chatId.IsDefault() || chatId.In(0, long.MinValue, long.MaxValue))
        {
            throw new ChatIdArgException();
        }
    }

    internal static void ChatIdValidOrThrow(long chatId)
    {
        if (chatId.IsDefault() || chatId.In(0, long.MinValue, long.MaxValue))
        {
            throw new ChatIdArgException();
        }
    }

    private static void TextLengthValidOrThrow(string? text)
    {
        if (text?.Length > StateContextConstant.TextLength)
        {
            throw new TextLengthException(text.Length, StateContextConstant.TextLength);
        }
    }

    private static void MediaGroupValidOrThrow(IReadOnlyList<FileDataBase>? mediaDatas)
    {
        if (mediaDatas.IsNull()
            || mediaDatas!.Count < MediaGroupConstant.MinCount
            || mediaDatas.Count > MediaGroupConstant.MaxCount
           )
        {
            throw new MediaGroupCountException(mediaDatas?.Count ?? 0);
        }

        foreach (var mediaData in mediaDatas)
        {
            if (mediaData.IsNull() || mediaData!.Bytes.IsNull())
            {
                throw new MediaGroupDataException();
            }
        }
    }

    /// <summary>
    /// Default <c>botApi.maxUploadBytes</c> of the local Bot API gateway: the total size of one
    /// multipart upload (20 MiB). Above it the gateway answers 413 and the request can never succeed.
    /// </summary>
    private const long GatewayMaxUploadBytes = 20L * 1024 * 1024;

    /// <summary>
    /// P2-2 (REQ-19/REQ-TB-35): pre-send check of the total multipart size against the gateway upload
    /// limit. Applied only while a local Bot API gateway is configured — api.telegram.org has a
    /// different (much larger) limit — so an oversized request is rejected with a clear error before
    /// any transport call instead of failing with 413 after the upload.
    /// </summary>
    private void UploadSizeValidOrThrow(IEnumerable<FileDataBase> files)
    {
        if (!IsGatewayConfigured())
        {
            return;
        }

        long totalBytes = 0;

        foreach (var file in files)
        {
            if (file.IsNotNull() && file!.Bytes.IsNotNull())
            {
                totalBytes += file.Bytes.Length;
            }
        }

        if (totalBytes > GatewayMaxUploadBytes)
        {
            throw new ArgumentException(
                $"Суммарный размер вложений {totalBytes} байт превышает лимит {GatewayMaxUploadBytes} байт (20 MiB) одной multipart-отправки локального шлюза Bot API (botApi.maxUploadBytes, REQ-19/REQ-TB-35)",
                nameof(files)
                );
        }
    }

    /// <summary>
    /// Whether the bot is configured to talk to a local Bot API gateway
    /// (<see cref="TBotSetting.Proxy"/>.<see cref="TBotSettingProxy.Url"/>, or the legacy
    /// <see cref="TBotSetting.BaseUrl"/>).
    /// </summary>
    private bool IsGatewayConfigured()
    {
        var setting = telegramContext.GetBotSetting();

        return !string.IsNullOrWhiteSpace(setting.Proxy?.Url) || !string.IsNullOrWhiteSpace(setting.BaseUrl);
    }

    private static void CallbackQueryValidOrThrow(CallbackQuery? callbackQueryOrNull)
    {
        if (callbackQueryOrNull.IsNull())
        {
            throw new CallbackQueryArgException();
        }
    }

    public static void MessageIdValidOrThrow(long messageId)
    {
        if (messageId.IsDefault() || messageId.In(0, long.MinValue, long.MaxValue))
        {
            throw new MessageIdArgException();
        }
    }
}