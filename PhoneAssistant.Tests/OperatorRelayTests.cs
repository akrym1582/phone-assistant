using System.Security.Cryptography;
using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>内部音声中継の接続権と送信先の境界を確認します。</summary>
public sealed class OperatorRelayTests
{
    /// <summary>署名が正しくても別の中継先、方向、通話、試行、用途では合流しません。</summary>
    [Fact]
    public void GrantsAreBoundToNodeRoomRoleAndGeneration()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var token = RelayProtocol.Issue(key, 0, "call", "attempt", 3, RelayProtocol.Phone);
        var grant = RelayProtocol.Verify(key, 0, token, false);
        Assert.NotNull(grant);
        Assert.Equal(RelayProtocol.Phone, grant.Role);
        Assert.Equal(3, grant.Generation);
        Assert.Null(RelayProtocol.Verify(key, 1, token, false));
        Assert.Null(RelayProtocol.Verify(key, 0, token, true));
        Assert.Null(RelayProtocol.Verify(RandomNumberGenerator.GetBytes(32), 0, token, false));
        var altered = Convert.FromBase64String(token[7..]);
        altered[1] = RelayProtocol.Browser;
        Assert.Null(RelayProtocol.Verify(key, 0, "Bearer " + Convert.ToBase64String(altered), false));
        var peer = Browser("call", "attempt");
        Assert.Equal(grant.Room, peer.Room);
        Assert.NotEqual(grant.Nonce, peer.Nonce);
        Assert.NotEqual(grant.Room, Browser("other", "attempt").Room);
        Assert.NotEqual(grant.Room, Browser("call", "other").Room);
        Assert.False(RelayProtocol.ValidHint("内容を含む通知は拒否します。"));
        Assert.True(RelayProtocol.ValidHint(Guid.NewGuid().ToString("N")));

        RelayProtocol.Grant Browser(string call, string attempt) =>
            RelayProtocol.Verify(key, 0, RelayProtocol.Issue(key, 0, call, attempt, 3, RelayProtocol.Browser), false)!;
    }

    /// <summary>署名鍵が短い場合や個別の暗号化エンドポイントを指定できない場合は起動時に拒否します。</summary>
    [Fact]
    public void InvalidConfigurationIsRejectedBeforeWaitingForCalls()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        const string url = "wss://node.example.test/relay";
        Assert.Throws<InvalidOperationException>(() => RelayConnection.Validate(new() { OperatorRelayUrls = [url] }));
        Assert.Throws<InvalidOperationException>(() => RelayConnection.Validate(new() { OperatorRelayKey = key }));
        Assert.Throws<InvalidOperationException>(() => Validate(url, url));
        Assert.Throws<InvalidOperationException>(() => Validate("ws://node.example.test/relay"));
        Assert.Throws<InvalidOperationException>(() => Validate(url + "?secret=value"));
        Assert.Throws<InvalidOperationException>(() => Validate("wss://node.example.test/control"));
        Validate(url);

        void Validate(params string[] urls) => RelayConnection.Validate(new PhoneOptions { OperatorRelayUrls = urls, OperatorRelayKey = key });
    }
}
