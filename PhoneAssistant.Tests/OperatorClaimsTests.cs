using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PhoneAssistant.Models;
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
        var options = new PhoneOptions { DistributedReceptionEnabled = true, OperatorRelayUrls = ["wss://relay.test/relay"] };
        OperatorDesk Desk() => new(Mock.Of<IHubContext<OperatorHub>>(), settings, store, options, NullLogger<OperatorDesk>.Instance);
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
        Assert.Null(await first.Connect(id, "wrong", User, ct));
        var accepted = await Task.WhenAll(first.Connect(id, ticket, User, ct), first.Connect(id, ticket, User, ct));
        Assert.Same(offer, Assert.Single(accepted, connection => connection != null));
        Assert.Null((await store.Read<OperatorLease>("operatorLease", Caller, ct))!.Hash);
        await first.BrowserClosed(offer);
        var retry = await second.Reconnect(id, User, ct);
        Assert.NotNull(retry);
        Assert.NotEqual(ticket, retry);
        Assert.Null(await first.Connect(id, ticket, User, ct));
        Assert.Same(offer, await first.Connect(id, retry, User, ct));
        Assert.Null(await second.Reconnect(id, User, ct));
    }
}
