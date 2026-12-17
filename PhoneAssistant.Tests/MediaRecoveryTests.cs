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
}
