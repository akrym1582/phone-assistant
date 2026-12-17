using Microsoft.Azure.Cosmos;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>両回線で音声の担当権を照合し、期限切れや別の世代への上書きを防ぎます。</summary>
/// <param name="records">複数プロセスが共有する保存先。</param>
/// <param name="kind">回線ごとの制御文書の種別。</param>
/// <param name="clock">有効期限を判定する時計。</param>
internal sealed class MediaLeaseStore(IRecords records, string kind, TimeProvider clock)
{
    /// <summary>Gets the owner ID. 同じ回線を担当する別プロセスと区別します。</summary>
    internal string Owner { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Gets the next expiration time. 音声受付と更新で同じ有効期間を使います。</summary>
    internal long NewDue => Tick + 15000;

    private long Tick => clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>検索開始時に期限を迎えた制御文書だけを照合します。</summary>
    /// <param name="ct">監視の停止。</param>
    /// <returns>期限切れまたは照合待ちの制御文書。</returns>
    internal IAsyncEnumerable<MediaLease> Due(CancellationToken ct)
    {
        var now = Tick;
        return records is CosmosRecords cosmos
            ? cosmos.Query<MediaLease>(kind, new QueryDefinition("SELECT c.data FROM c WHERE c.data.due <= @now").WithParameter("@now", now), ct)
            : records.List<MediaLease>(kind, ct).Where(item => item.Due <= now);
    }

    /// <summary>保存直前に再照合し、ほかの担当者が更新した場合は操作を中止します。</summary>
    /// <param name="expected">操作前に読み取った版。</param>
    /// <param name="next">競合がない場合に保存する版。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>取得した版。競合時や期限切れ後の音声開始時は空。</returns>
    internal async Task<MediaLease?> Change(MediaLease expected, MediaLease next, CancellationToken ct)
    {
        var saved = await records.Update<MediaLease>(
            kind,
            expected.Id,
            old => old == expected && (next.Phase != "active" || old.Due > Tick)
                ? next : old ?? throw new InvalidOperationException(),
            ct);
        return ReferenceEquals(next, saved) ? saved : null;
    }

    /// <summary>現在音声を扱っている所有者だけが期限を延長できます。</summary>
    /// <param name="lease">前回取得した担当権。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>更新した担当権。担当を失った場合は空。</returns>
    internal Task<MediaLease?> Renew(MediaLease lease, CancellationToken ct) =>
        lease.Owner == Owner && lease.Phase == "active" && lease.Due > Tick
            ? Change(lease, lease with { Due = NewDue }, ct)
            : Task.FromResult<MediaLease?>(null);

    /// <summary>保存先の応答を待ち続けても、期限の手前で音声と外部操作を停止します。</summary>
    /// <param name="lease">現在の接続が取得した担当権。</param>
    /// <param name="stop">電話音声、録音と AI の共通停止通知。</param>
    /// <returns>音声終了までの所有期限更新。</returns>
    /// <param name="log">秘密値を含めない障害記録。</param>
    internal async Task Maintain(MediaLease lease, CancellationTokenSource stop, ILogger log)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var remaining = lease.Due - Tick - 1500;
                if (remaining <= 0)
                {
                    break;
                }

                stop.CancelAfter(TimeSpan.FromMilliseconds(remaining));
                await Task.Delay(TimeSpan.FromSeconds(5), clock, stop.Token);
                var renewed = await Renew(lease, stop.Token);
                if (renewed == null)
                {
                    break;
                }

                lease = renewed;
            }
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            log.LogWarning("Media renewal failed {Call} {Error}", lease.Id, e.GetType().Name);
        }
        finally
        {
            await stop.CancelAsync();
        }
    }
}
