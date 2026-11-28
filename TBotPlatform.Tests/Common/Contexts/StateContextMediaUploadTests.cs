#nullable enable
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IO;
using Moq;
using NUnit.Framework;
using TBotPlatform.Common.Contexts.AsyncDisposable;
using TBotPlatform.Contracts.Abstractions.Contexts;
using TBotPlatform.Contracts.Abstractions.Factories;
using TBotPlatform.Contracts.Abstractions.Queues;
using TBotPlatform.Contracts.Bots.Config;
using TBotPlatform.Contracts.Bots.FileDatas;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace TBotPlatform.Tests.Common.Contexts;

/// <summary>
/// Tests of the pre-send multipart size check in the StateContext media wrappers
/// (P2-2, REQ-19/REQ-TB-35): the local Bot API gateway accepts up to 20 MiB
/// (<c>botApi.maxUploadBytes</c>) per upload, so an oversized request is rejected with a clear error
/// before any transport call, while api.telegram.org (much larger limit) is not affected.
/// </summary>
[TestFixture]
public class StateContextMediaUploadTests
{
    private const long MaxUploadBytes = 20L * 1024 * 1024;

    private static readonly TBotSetting GatewaySetting = new()
    {
        BotName = "bot",
        Token = "123:token",
        Proxy = new TBotSettingProxy { Url = "http://localhost:8081" },
    };

    private static readonly TBotSetting PlainSetting = new()
    {
        BotName = "bot",
        Token = "123:token",
    };

    [Test]
    public async Task SendPhoto_WhenGatewayConfiguredAndFileExceeds20MiB_ThrowsBeforeAnyRequest()
    {
        var telegramContext = new Mock<ITelegramContext>();
        telegramContext.Setup(x => x.GetBotSetting()).Returns(GatewaySetting);

        await using var stateContext = CreateStateContext(telegramContext.Object);

        var file = new FileDataBase { Name = "big.jpg", Bytes = new byte[MaxUploadBytes + 1] };

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => stateContext.SendPhoto(file, CancellationToken.None)
            );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.Message, Does.Contain("20 MiB"), "ошибка должна называть лимит 20 MiB (REQ-TB-35)");
            Assert.That(exception.Message, Does.Contain("REQ-TB-35"));
        }

        telegramContext.Verify(x => x.SendRequest(It.IsAny<SendPhotoRequest>(), It.IsAny<CancellationToken>()), Times.Never, "запрос сверх лимита не должен уходить на транспорт (P2-2)");
    }

    [Test]
    public async Task SendDocument_WhenGatewayConfiguredAndFileExceeds20MiB_ThrowsBeforeAnyRequest()
    {
        var telegramContext = new Mock<ITelegramContext>();
        telegramContext.Setup(x => x.GetBotSetting()).Returns(GatewaySetting);

        await using var stateContext = CreateStateContext(telegramContext.Object);

        var file = new FileDataBase { Name = "big.zip", Bytes = new byte[MaxUploadBytes + 1] };

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => stateContext.SendDocument(file, CancellationToken.None)
            );

        Assert.That(exception!.Message, Does.Contain("20 MiB"));
        telegramContext.Verify(x => x.SendRequest(It.IsAny<SendDocumentRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task SendMediaGroup_WhenTotalSizeExceeds20MiB_ThrowsBeforeAnyRequest()
    {
        var telegramContext = new Mock<ITelegramContext>();
        telegramContext.Setup(x => x.GetBotSetting()).Returns(GatewaySetting);

        await using var stateContext = CreateStateContext(telegramContext.Object);

        var files = new[]
        {
            new FileDataBase { Name = "a.jpg", Bytes = new byte[11 * 1024 * 1024] },
            new FileDataBase { Name = "b.jpg", Bytes = new byte[11 * 1024 * 1024] },
        };

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => stateContext.SendMediaGroup(files, CancellationToken.None)
            );

        Assert.That(exception!.Message, Does.Contain("20 MiB"));
        telegramContext.Verify(x => x.SendRequest(It.IsAny<SendMediaGroupRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task SendPhoto_ExactlyAt20MiB_ProceedsToTransport()
    {
        var telegramContext = new Mock<ITelegramContext>();
        telegramContext.Setup(x => x.GetBotSetting()).Returns(GatewaySetting);
        telegramContext
            .Setup(x => x.SendRequest(It.IsAny<SendPhotoRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Message());

        await using var stateContext = CreateStateContext(telegramContext.Object);

        var file = new FileDataBase { Name = "ok.jpg", Bytes = new byte[MaxUploadBytes] };

        var message = await stateContext.SendPhoto(file, CancellationToken.None);

        Assert.That(message, Is.Not.Null);
        telegramContext.Verify(x => x.SendRequest(It.IsAny<SendPhotoRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task SendPhoto_WithoutGateway_DoesNotPreCheckUploadSize()
    {
        // api.telegram.org has a different (much larger) limit: the 20 MiB pre-check is gateway-only.
        var telegramContext = new Mock<ITelegramContext>();
        telegramContext.Setup(x => x.GetBotSetting()).Returns(PlainSetting);
        telegramContext
            .Setup(x => x.SendRequest(It.IsAny<SendPhotoRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Message());

        await using var stateContext = CreateStateContext(telegramContext.Object);

        var file = new FileDataBase { Name = "big.jpg", Bytes = new byte[MaxUploadBytes + 1] };

        var message = await stateContext.SendPhoto(file, CancellationToken.None);

        Assert.That(message, Is.Not.Null);
        telegramContext.Verify(x => x.SendRequest(It.IsAny<SendPhotoRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static StateContext CreateStateContext(ITelegramContext telegramContext)
    {
        var provider = new ServiceCollection().BuildServiceProvider();

        return new(
            provider.CreateAsyncScope(),
            stateHistory: null,
            Mock.Of<IStateBindFactory>(),
            telegramContext,
            Mock.Of<IDelayQueue>(),
            new RecyclableMemoryStreamManager(),
            chatId: 42
            );
    }

    private static Message Message() => new();
}