#nullable enable
using TBotPlatform.Contracts.Bots.FileDatas;
using TBotPlatform.Contracts.Bots.Markups;
using TBotPlatform.Extension;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace TBotPlatform.Common.Contexts.AsyncDisposable;

internal partial class StateContext
{
    public Task<Message> SendOrUpdateTextMessage(
        string text,
        InlineMarkupList inlineMarkupList,
        FileDataBase photoData,
        bool disableNotification,
        CancellationToken cancellationToken
        )
    {
        InlineKeyboardMarkup? inlineKeyboard = null;

        if (inlineMarkupList.CheckAny())
        {
            inlineKeyboard = new InlineMarkupMassiveList
                {
                    new()
                    {
                        InlineMarkups = inlineMarkupList,
                        ButtonsPerRow = 1,
                    },
                }.Map();
        }

        return SendOrUpdateTextMessage(text, inlineKeyboard, photoData, disableNotification, cancellationToken);
    }

    public Task<Message> SendOrUpdateTextMessage(
        string text,
        InlineMarkupList inlineMarkupList,
        FileDataBase photoData,
        CancellationToken cancellationToken
        ) => SendOrUpdateTextMessage(text, inlineMarkupList, photoData, disableNotification: false, cancellationToken);

    public Task<Message> SendOrUpdateTextMessage(
        string text,
        InlineMarkupList inlineMarkupList,
        bool disableNotification,
        CancellationToken cancellationToken
        )
    {
        InlineKeyboardMarkup? inlineKeyboard = null;

        if (inlineMarkupList.CheckAny())
        {
            inlineKeyboard = new InlineMarkupMassiveList
            {
                new()
                {
                    InlineMarkups = inlineMarkupList,
                    ButtonsPerRow = 1,
                },
            }.Map();
        }

        return SendOrUpdateTextMessage(text, inlineKeyboard, photoData: null, disableNotification, cancellationToken);
    }

    public Task<Message> SendOrUpdateTextMessage(string text, InlineMarkupList inlineMarkupList, CancellationToken cancellationToken)
        => SendOrUpdateTextMessage(text, inlineMarkupList, disableNotification: false, cancellationToken);

    public Task<Message> SendOrUpdateTextMessage(
        string text,
        InlineMarkupMassiveList? inlineMarkupMassiveList,
        bool disableNotification,
        CancellationToken cancellationToken
        )
    {
        InlineKeyboardMarkup? inlineKeyboard = null;

        if (inlineMarkupMassiveList.CheckAny())
        {
            inlineKeyboard = inlineMarkupMassiveList!.Map();
        }

        return SendOrUpdateTextMessage(text, inlineKeyboard, photoData: null, disableNotification, cancellationToken);
    }

    public Task<Message> SendOrUpdateTextMessage(string text, InlineMarkupMassiveList inlineMarkupMassiveList, CancellationToken cancellationToken)
        => SendOrUpdateTextMessage(text, inlineMarkupMassiveList, disableNotification: false, cancellationToken);

    public Task<Message> SendOrUpdateTextMessage(string text, bool disableNotification, CancellationToken cancellationToken)
        => SendOrUpdateTextMessage(
            text,
            inlineMarkupMassiveList: null,
            disableNotification,
            cancellationToken
            );

    public Task<Message> SendOrUpdateTextMessage(string text, CancellationToken cancellationToken)
        => SendOrUpdateTextMessage(
            text,
            inlineMarkupMassiveList: null,
            disableNotification: false,
            cancellationToken
            );

    private async Task<Message> SendOrUpdateTextMessage(
        string text,
        InlineKeyboardMarkup? inlineKeyboard,
        FileDataBase? photoData,
        bool disableNotification,
        CancellationToken cancellationToken
        )
    {
        ChatIdValidOrThrow();
        TextLengthValidOrThrow(text);

        if (photoData.IsNotNull())
        {
            UploadSizeValidOrThrow([photoData!]);

            // If the request came from a button of a message with a photo, the media is updated in place:
            // the message is neither deleted nor re-sent, so its position in the chat history is preserved
            if (ChatUpdate.IsNotNull() && ChatUpdate!.CallbackQuery.WithPhoto())
            {
                CallbackQueryValidOrThrow(ChatUpdate.CallbackQuery);

                await using var mediaStream = mgr.GetStream(photoData!.Bytes);

                var media = new InputMediaPhoto(InputFile.FromStream(mediaStream, photoData.Name))
                {
                    Caption = text,
                    ParseMode = ParseMode,
                };

                return await telegramContext.EditMessageMedia(
                    chatId,
                    ChatUpdate.CallbackQuery!.Message!.MessageId,
                    media,
                    replyMarkup: inlineKeyboard,
                    cancellationToken: cancellationToken
                    );
            }

            var checkToDelete = ChatUpdate.IsNotNull()
                                && ChatUpdate!.CallbackQuery.IsNotNull()
                                && (DateTime.UtcNow - ChatUpdate.CallbackQuery!.Message!.Date).TotalDays < 1;

            if (checkToDelete)
            {
                CallbackQueryValidOrThrow(ChatUpdate?.CallbackQuery);

                await telegramContext.DeleteMessage(chatId, ChatUpdate!.CallbackQuery!.Message!.MessageId, cancellationToken);
            }

            await using var fileStream = mgr.GetStream(photoData!.Bytes);
            return await telegramContext.SendPhoto(
                chatId,
                InputFile.FromStream(fileStream),
                text,
                ParseMode,
                replyMarkup: inlineKeyboard,
                disableNotification: disableNotification,
                cancellationToken: cancellationToken
                );
        }

        if (MarkupNextState.IsNull())
        {
            return await telegramContext.SendMessage(
                chatId,
                text,
                ParseMode,
                replyMarkup: inlineKeyboard,
                disableNotification: disableNotification,
                cancellationToken: cancellationToken
                );
        }

        CallbackQueryValidOrThrow(ChatUpdate!.CallbackQuery);

        return ChatUpdate.CallbackQuery.WithPhoto()
            ? await telegramContext.EditMessageCaption(
                chatId,
                ChatUpdate.CallbackQuery!.Message!.Id,
                text,
                ParseMode,
                replyMarkup: inlineKeyboard,
                cancellationToken: cancellationToken
                )
            : await telegramContext.EditMessageText(
                chatId,
                ChatUpdate.CallbackQuery!.Message!.MessageId,
                text,
                ParseMode,
                replyMarkup: inlineKeyboard,
                cancellationToken: cancellationToken
                );
    }
}