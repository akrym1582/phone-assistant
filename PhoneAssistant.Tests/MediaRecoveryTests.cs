using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>転送と復旧で共有する区間および再接続の境界を検証します。</summary>
public sealed class MediaRecoveryTests
{
    /// <summary>通話中の区間だけを閉じ、二重に処理しても既存の終了時刻を変更しません。</summary>
    [Fact]
    public void CloseOpenPreservesRecordedTimes()
    {
        var at = DateTimeOffset.UnixEpoch;
        AudioSegment[] segments = [new("previous", at, at.AddSeconds(1)), new("current", at.AddSeconds(2))];
        var closed = MediaRecovery.CloseOpen(segments, at.AddSeconds(3));
        Assert.Equal(segments[0], closed[0]);
        Assert.Equal(at.AddSeconds(3), closed[1].Ended);
        Assert.Null(segments[1].Ended);
        Assert.Equal(closed, MediaRecovery.CloseOpen(closed, at.AddSeconds(4)));
    }

    /// <summary>再接続は最大2回まで許可し、接続期限は復旧期限を超えません。</summary>
    [Fact]
    public void RetryLimitsIncludeDeadline()
    {
        var now = DateTimeOffset.UnixEpoch;
        var deadline = now.AddSeconds(30);
        Assert.False(MediaRecovery.Exhausted(deadline.AddTicks(-1), deadline, 1));
        Assert.True(MediaRecovery.Exhausted(deadline, deadline, 1));
        Assert.True(MediaRecovery.Exhausted(now, deadline, 2));
        Assert.Equal(now.AddSeconds(15), MediaRecovery.TicketUntil(now, deadline));
        Assert.Equal(deadline, MediaRecovery.TicketUntil(now.AddSeconds(20), deadline));
    }

    /// <summary>転送中の切断は一度だけ記録し、復帰後に遅れた通知が来ても再度切断扱いにしません。</summary>
    [Fact]
    public void MediaEndOnlyUpdatesObservedTransfer()
    {
        var now = DateTimeOffset.UtcNow;
        var attempt = new Transfer("first", "d", "t", "sales", "営業", "test", "相談", now, "dialing") { Ntt = new("ringing", now) };
        var call = new CallRecord("id", "test", now, "p", "k") { Transfers = [attempt] };
        var ended = NttTransfers.MarkMediaEnded(call, attempt);
        Assert.True(Assert.Single(ended.Transfers).Ntt!.MediaEnded);
        Assert.Same(ended, NttTransfers.MarkMediaEnded(ended, attempt));
        var resumed = call with { Transfers = [attempt with { Ntt = new("returning", now) }] };
        Assert.Same(resumed, NttTransfers.MarkMediaEnded(resumed, attempt));
        var next = call with { Transfers = [attempt, attempt with { Id = "second" }] };
        Assert.Same(next, NttTransfers.MarkMediaEnded(next, attempt));
    }

    /// <summary>先着した通知を維持し、部署側の通話を音声復旧に流用しないことを確認します。</summary>
    /// <returns>親通話と通知の保存を待つタスク。</returns>
    [Fact]
    public async Task ChildCannotBeBoundToAnotherAttemptOrParent()
    {
        using var files = new TestFiles();
        var legs = new NttLegStore(files.Repository);
        var ct = TestContext.Token;
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddDays(1);
        await legs.Notify("child", new(now.AddMinutes(5), Answered: now), ct);
        await legs.Bind("child", "parent", "first", expires, ct);
        await legs.Notify("child", new(now.AddMinutes(5), Answered: now.AddSeconds(1), Result: "completed"), ct);
        var saved = await legs.Bind("child", "parent", "first", expires, ct);
        Assert.Equal(now, saved.Answered);
        Assert.Equal("completed", saved.Result);
        Assert.Equal(expires, saved.Expires);
        await Assert.ThrowsAsync<InvalidDataException>(() => legs.Bind("child", "parent", null, expires, ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => legs.Bind("child", "other", "first", expires, ct));
        Assert.Equal(saved, await legs.Read("child", ct));
    }
}
