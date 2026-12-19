using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>共有する永続ストアを通して、別プロセスに相当する二つの受電窓口を競合させます。</summary>
public sealed class OperatorClaimsTests
{
    private const string Caller = "CA00000000000000000000000000000001";
    private const string User = "00000000-0000-0000-0000-000000000001/00000000-0000-0000-0000-000000000002";

    /// <summary>自動転送と手動介入の競合、および一回限りの本人用チケットを確認します。</summary>
    /// <returns>保存した担当権と期限を照合するタスク。</returns>
    [Fact]
    public async Task SharedClaimExcludesManualAndConsumesTicketOnlyOnce()
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var settings = new SettingsService(store, new SettingsTests.TestPublisher());
        var ct = TestContext.Token;
        await settings.Publish(
            Publication.Initial.Settings with
            {
                Departments = [new("sales", "営業", "見積もり", [], string.Empty, true, true, [User])],
            },
            "initial",
            ct);
        var options = new PhoneOptions
        {
            PublicOrigin = "https://example.test",
            TwilioNumber = "+81311112222",
            TwilioAccountSid = "account",
            TwilioAuthToken = "test",
            TwilioWebRtcEnabled = true,
            TwilioApiKeySid = "key",
            TwilioApiKeySecret = "test",
        };
        var phone = new Telephony(options);
        var ntt = new NttCpaas(options, phone, Mock.Of<IHttpClientFactory>());
        OperatorDesk Desk() => new(Mock.Of<IHubContext<OperatorHub>>(), settings, store, options, phone, ntt, NullLogger<OperatorDesk>.Instance);
        using var first = Desk();
        using var second = Desk();
        first.Register(Caller, _ => true, generation: "1");
        await first.SetWaiting("one", User, true, ["sales"], ct);
        await second.SetWaiting("two", User, true, ["sales"], ct);
        var id = Guid.NewGuid().ToString("N");
        var offer = await first.Invite(id, "sales", "営業", "相談", DateTimeOffset.UtcNow.AddSeconds(20), ct, Caller);
        Assert.NotNull(offer);
        Assert.False(await second.CanTake(Caller, ct));
        Assert.Null(await second.TakeShared(Caller, "sales", User, ct));
        Assert.Null(await first.Claim(id, "wrong", User, ["sales"], ct));
        Assert.Null(await second.Claim(id, "two", User, ["other"], ct));
        var claims = await Task.WhenAll(first.Claim(id, "one", User, ["sales"], ct), second.Claim(id, "two", User, ["sales"], ct));
        var ticket = Assert.Single(claims, token => token != null)!;
        var saved = await store.Read<OperatorLease>("operatorLease", Caller, ct);
        Assert.NotNull(saved);
        Assert.NotNull(saved.Hash);
        Assert.NotEqual(ticket, saved.Hash);
        Assert.False(await first.Connect(id, "wrong", User, ct));
        var accepted = await Task.WhenAll(first.Connect(id, ticket, User, ct), first.Connect(id, ticket, User, ct));
        Assert.Single(accepted, connection => connection);
        Assert.Null((await store.Read<OperatorLease>("operatorLease", Caller, ct))!.Hash);
        Assert.False(await first.Connect(id, ticket, User, ct));
        await first.Sync(ct);
        Assert.Equal(OperatorDesk.Address(ticket), await offer.Ready.Task.WaitAsync(ct));
    }

    /// <summary>旧待機世代の送信完了が再登録後の着信通知を抑止しないことを確認します。</summary>
    /// <returns>送信と待機切り替えの競合を照合するタスク。</returns>
    [Fact]
    public async Task WaitingResumeDuringIncomingDeliveryReplaysOnlyNewEpoch()
    {
        using var files = new TestFiles();
        var ct = TestContext.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveries = 0;
        var proxy = new Mock<IClientProxy>();
        proxy.Setup(p => p.SendCoreAsync("Incoming", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Returns(async (string method, object?[] args, CancellationToken token) =>
            {
                if (Interlocked.Increment(ref deliveries) == 1)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                }
            });
        using var desk = CreateDesk(files, proxy, out _);
        await desk.SetWaiting("same", User, true, ["sales"], ct);
        var offer = await desk.Invite(
            Guid.NewGuid().ToString("N"),
            "sales",
            "営業",
            "相談",
            DateTimeOffset.UtcNow.AddSeconds(20),
            ct,
            Caller);
        Assert.NotNull(offer);
        var inFlight = desk.Sync(ct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // 背景照合を止めた状態で待機解除と再開を両方完了させる。
            Assert.Empty(await desk.SetWaiting("same", User, false, ["sales"], ct));
            Assert.Equal(new[] { "sales" }, await desk.SetWaiting("same", User, true, ["sales"], ct));
        }
        finally
        {
            release.TrySetResult();
            await inFlight;
        }

        await desk.Sync(ct);
        Assert.Equal(2, deliveries);
        await desk.Sync(ct);
        Assert.Equal(2, deliveries);
        await desk.Finish(offer);
    }

    /// <summary>一部に届いた可能性がある送信は、次の照合で再試行または取り下げます。</summary>
    /// <param name="claimed">再試行前に受電権を確保する場合は真。</param>
    /// <returns>失敗後の通知回数を検証するタスク。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedDeliveryIsRetriedOrDismissed(bool claimed)
    {
        using var files = new TestFiles();
        var proxy = new Mock<IClientProxy>();
        proxy.SetupSequence(p => p.SendCoreAsync("Incoming", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException()).Returns(Task.CompletedTask);
        using var desk = CreateDesk(files, proxy, out _);
        var ct = TestContext.Token;
        await desk.SetWaiting("one", User, true, ["sales"], ct);
        var id = Guid.NewGuid().ToString("N");
        Assert.NotNull(await desk.Invite(id, "sales", "営業", "相談", DateTimeOffset.UtcNow.AddSeconds(20), ct, Caller));
        await Assert.ThrowsAsync<IOException>(() => desk.Sync(ct));
        if (claimed)
        {
            Assert.NotNull(await desk.Claim(id, "one", User, ["sales"], ct));
        }

        await desk.Sync(ct);
        await desk.Sync(ct);
        proxy.Verify(p => p.SendCoreAsync("Incoming", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Exactly(claimed ? 1 : 2));
        proxy.Verify(p => p.SendCoreAsync("Dismiss", It.Is<object?[]>(a => (string?)a[0] == id), It.IsAny<CancellationToken>()), Times.Exactly(claimed ? 1 : 0));
    }

    /// <summary>別タブの配送履歴を保ち、異なる通話に同時応答しても担当者は一件だけ確保できます。</summary>
    /// <returns>接続別の通知と担当者の排他を確認するタスク。</returns>
    [Fact]
    public async Task ReplacingTabPreservesOtherDeliveryAndUserSlot()
    {
        using var files = new TestFiles();
        var proxy = new Mock<IClientProxy>();
        using var desk = CreateDesk(files, proxy, out var clients);
        var ct = TestContext.Token;
        await desk.SetWaiting("old", User, true, ["sales"], ct);
        await desk.SetWaiting("stable", User, true, ["sales"], ct);
        await desk.SetWaiting("other", "outsider", true, ["sales"], ct);
        var id = Guid.NewGuid().ToString("N");
        var expires = DateTimeOffset.UtcNow.AddSeconds(20);
        Assert.NotNull(await desk.Invite(id, "sales", "営業", "相談", expires, ct, Caller));
        await desk.Sync(ct);
        clients.Verify(c => c.Clients(It.Is<IReadOnlyList<string>>(ids => ids.Count == 2 && ids.Contains("old") && ids.Contains("stable"))), Times.Once);
        desk.Leave("old");
        await desk.SetWaiting("new", User, true, ["sales"], ct);
        await desk.Sync(ct);
        await desk.Sync(ct);
        clients.Verify(c => c.Clients(It.Is<IReadOnlyList<string>>(ids => ids.Count == 1 && ids[0] == "new")), Times.Once);
        proxy.Verify(p => p.SendCoreAsync("Incoming", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        var second = Guid.NewGuid().ToString("N");
        Assert.NotNull(await desk.Invite(second, "sales", "営業", "相談", expires, ct, "CA" + Guid.NewGuid().ToString("N")));
        var tickets = await Task.WhenAll(desk.Claim(id, "stable", User, ["sales"], ct), desk.Claim(second, "new", User, ["sales"], ct));
        Assert.Single(tickets, t => t != null);
    }

    /// <summary>設定の読み込み中に期限を過ぎたり、通知先から外れたりした場合は送信しません。</summary>
    /// <param name="change">着信作成後に起こす設定または期限の変化。</param>
    /// <returns>送信前の再確認を検証するタスク。</returns>
    [Theory]
    [InlineData("expired")]
    [InlineData("disabled")]
    [InlineData("webOff")]
    [InlineData("removed")]
    public async Task RechecksEligibilityBeforeDelivery(string change)
    {
        using var files = new TestFiles();
        var proxy = new Mock<IClientProxy>();
        var source = new Mock<IRecords>();
        using var desk = CreateDesk(files, proxy, out _, source);
        var ct = TestContext.Token;
        await desk.SetWaiting("one", User, true, ["sales"], ct);
        var expires = DateTimeOffset.UtcNow.AddSeconds(change == "expired" ? 2 : 20);
        Assert.NotNull(await desk.Invite(Guid.NewGuid().ToString("N"), "sales", "営業", "相談", expires, ct, Caller));
        var pending = new TaskCompletionSource<Publication?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Setup(s => s.Read<Publication>("publication", "test", ct))
            .Callback(() => entered.SetResult()).Returns(pending.Task);
        var sync = desk.Sync(ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        if (change == "expired")
        {
            while (DateTimeOffset.UtcNow < expires)
            {
                await Task.Delay(25, ct);
            }
        }

        pending.SetResult(Published(change));
        await sync;
        proxy.Verify(p => p.SendCoreAsync("Incoming", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Publication Published(string change) => Publication.Initial with
    {
        Settings = Publication.Initial.Settings with
        {
            Departments = change == "removed" ? [] :
                [new("sales", "営業", "見積もり", [], string.Empty, change != "disabled", change != "webOff", [User])],
        },
    };

    private static OperatorDesk CreateDesk(TestFiles files, Mock<IClientProxy> proxy, out Mock<IHubClients> clients, Mock<IRecords>? source = null)
    {
        source ??= new Mock<IRecords>();
        source.Setup(s => s.Read<string>("knowledge", "initial", It.IsAny<CancellationToken>())).ReturnsAsync(Publication.Initial.Settings.KnowledgeCsv);
        source.Setup(s => s.Read<PublicationPointer>("settings", "current", It.IsAny<CancellationToken>())).ReturnsAsync(new PublicationPointer("test"));
        source.Setup(s => s.Read<Publication>("publication", "test", It.IsAny<CancellationToken>())).ReturnsAsync(Published("active"));
        var settings = new SettingsService(source.Object, new SettingsTests.TestPublisher());
        clients = new Mock<IHubClients>();
        clients.Setup(c => c.Clients(It.IsAny<IReadOnlyList<string>>())).Returns(proxy.Object);
        var hub = new Mock<IHubContext<OperatorHub>>();
        hub.SetupGet(h => h.Clients).Returns(clients.Object);
        var options = new PhoneOptions
        {
            PublicOrigin = "https://example.test",
            TwilioNumber = "+81311112222",
            TwilioAccountSid = "account",
            TwilioAuthToken = "test",
            TwilioWebRtcEnabled = true,
            TwilioApiKeySid = "key",
            TwilioApiKeySecret = "test",
        };
        var phone = new Telephony(options);
        var ntt = new NttCpaas(options, phone, Mock.Of<IHttpClientFactory>());
        return new OperatorDesk(hub.Object, settings, files.Repository, options, phone, ntt, NullLogger<OperatorDesk>.Instance);
    }
}
