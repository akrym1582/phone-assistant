using System.Text.Json;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>音声を受けたプロセスだけが通話を担当し、別プロセスでは期限後に回線の状態を照合します。</summary>
/// <param name="calls">履歴と転送状態を共有する保存先。</param>
/// <param name="records">音声制御文書の条件付き更新先。</param>
/// <param name="api">契約回線への操作。</param>
/// <param name="options">実回線での再参加を許可する設定。</param>
/// <param name="clock">期限と排他制御の基準時刻。</param>
/// <param name="log">番号や会話を含めない運用記録。</param>
public sealed partial class NttRecovery(Calls calls, IRecords records, NttCpaas api, PhoneOptions options,
    TimeProvider clock, ILogger<NttRecovery> log) : IRecoveryProvider
{
    /// <summary>音声接続の所有者を照合する制御文書の種別。</summary>
    internal const string Kind = "nttlease";
    private readonly NttLegStore legs = new(records);
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly MediaLeaseStore leases = new(records, Kind, clock);

    /// <inheritdoc/>
    bool IRecoveryProvider.Configured => api.Enabled;

    private DateTimeOffset Now => clock.GetUtcNow();

    private long Tick => Now.ToUnixTimeMilliseconds();

    /// <inheritdoc/>
    async ValueTask<bool> IRecoveryProvider.Wait(CancellationToken ct)
    {
        // 終了通知を受けた場合は、次の定期照合を待たずに再開します。
        await wake.WaitAsync(TimeSpan.FromSeconds(3), ct);
        return true;
    }

    /// <inheritdoc/>
    IAsyncEnumerable<MediaLease> IRecoveryProvider.Due(CancellationToken ct) => Due(ct);

    /// <inheritdoc/>
    Task IRecoveryProvider.Process(MediaLease lease, CancellationToken ct) => Process(lease, ct);

    /// <summary>初回の発信要求を記録し、応答より先に WebSocket が到着しても認証できるようにします。</summary>
    /// <param name="call">着信履歴。</param>
    /// <param name="ct">処理の中止。</param>
    /// <returns>回線側の識別子が保存されるまでの処理。</returns>
    internal async Task Start(CallRecord call, CancellationToken ct)
    {
        var attempt = Guid.NewGuid().ToString("N");
        var ticket = Tick + 15000;
        var lease = await records.Update<MediaLease>(
            Kind,
            call.Id,
            old => old ?? new(call.Id, 1, attempt, "opening", Tick + 5500, Now.AddSeconds(30), call.Started.AddDays(call.RetentionDays), TicketUntil: ticket),
            ct);
        if (lease.Attempt != attempt)
        {
            return;
        }

        log.LogInformation("NTT initial request {Call} on {Instance}", call.Id, leases.Owner);
        try
        {
            await Attach(lease, await api.Connect(lease, null, ct), ct);
        }
        catch (Exception e) when (e is HttpRequestException or InvalidDataException or KeyNotFoundException or JsonException or TaskCanceledException)
        {
            log.LogWarning("NTT initial connection uncertain {Call} {Error}", call.Id, e.GetType().Name);
        }
    }

    /// <summary>照合中は音声を処理せず、使い捨ての受付権を確保したプロセスでのみ開始します。</summary>
    /// <param name="hello">接続直後のイベント。</param>
    /// <param name="ct">接続開始の期限。</param>
    /// <returns>音声の担当権。再送、失効、別世代なら空。</returns>
    internal async Task<MediaLease?> Accept(JsonElement hello, CancellationToken ct)
    {
        var id = hello.Text("historyId");
        if (!NttCpaas.IsHistoryId(id) || await Read(id, ct) is not { } initial || !api.Authenticate(initial, hello))
        {
            return null;
        }

        var accepted = false;
        var lease = await Update(
            id,
            old =>
        {
            accepted = old.Attempt == initial.Attempt && old.Owner == null && old.TicketUntil > Tick &&
                old.Phase is "opening" or "posting" or "waiting";
            return accepted ? old with { Owner = leases.Owner } : old;
        },
            ct);
        if (!accepted)
        {
            log.LogWarning("NTT duplicate or expired connection {Call} generation {Generation}", id, initial.Generation);
            return null;
        }

        while (lease.Attempt == initial.Attempt && lease.Owner == leases.Owner && lease.TicketUntil > Tick)
        {
            if (lease.Phase == "waiting")
            {
                var call = await calls.Get(id, ct);
                if (call is not { Status: "ntt_connecting", Ended: null, Ntt: { } link } ||
                    link.Generation != hello.Text("generation") || !CanResume(call) ||
                    (await legs.Read(link.Media, ct))?.Result != null)
                {
                    return null;
                }

                if (call.Transfers.LastOrDefault()?.Ntt is { Phase: "returning", Destination: { } child } &&
                    (await legs.Read(child, ct))?.Answered != null)
                {
                    return null;
                }

                if (lease.Generation > 1 && (!await api.Active(id[2..], ct) || !await api.Active(link.Media, ct) || !await SafeRoom(call, link, true, ct)))
                {
                    return null;
                }

                if (lease.TicketUntil <= Tick)
                {
                    return null;
                }

                var active = await leases.Change(lease, lease with { Phase = "active", Due = leases.NewDue, Worker = null }, ct);
                if (active != null)
                {
                    log.LogInformation("NTT media accepted {Call} generation {Generation} on {Instance}", id, lease.Generation, leases.Owner);
                }

                return active;
            }

            if (lease.Phase is not ("posting" or "opening"))
            {
                return null;
            }

            await Task.Delay(100, ct);
            lease = await Read(id, ct) ?? throw new InvalidOperationException();
        }

        return null;
    }

    /// <summary>保存先の応答を待ち続けても、期限の手前で音声と外部操作を停止します。</summary>
    /// <param name="lease">現在の接続が取得した担当権。</param>
    /// <param name="stop">電話音声、録音と AI の共通停止通知。</param>
    /// <returns>音声終了までの所有期限更新。</returns>
    internal Task Maintain(MediaLease lease, CancellationTokenSource stop) =>
        leases.Maintain(lease, stop, log);

    /// <summary>旧世代や期限切れの担当からは延長できません。</summary>
    /// <param name="lease">取得した担当権。</param>
    /// <param name="ct">更新期限。</param>
    /// <returns>更新された期限。所有権を失えば空。</returns>
    internal Task<MediaLease?> Renew(MediaLease lease, CancellationToken ct) => leases.Renew(lease, ct);

    /// <summary>ローカル切断と子通話の終了通知を同じ世代で重複排除します。</summary>
    /// <param name="id">元の着信。</param>
    /// <param name="generation">切断した音声の世代。</param>
    /// <param name="ct">書き込みの期限。</param>
    /// <returns>監視対象に登録する処理。</returns>
    internal async Task Lost(string id, string generation, CancellationToken ct)
    {
        if (await Read(id, ct) is not { } lease || generation != Number(lease))
        {
            return;
        }

        await Update(
            id,
            old => old.Attempt == lease.Attempt && old.Phase is "active" or "waiting"
            ? LostState(old) : old,
            ct);

        try
        {
            wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // すでに監視の再開が予約されています。
        }
    }

    /// <summary>通知先が音声担当と異なる場合も、現在の B の終了だけを復旧要求にします。</summary>
    /// <param name="raw">回線の通話 ID。</param>
    /// <param name="ct">受信処理の期限。</param>
    /// <returns>照合処理。</returns>
    internal async Task ChildEnded(string raw, CancellationToken ct)
    {
        if (await legs.Read(raw, ct) is { Parent: { } id, Attempt: null } &&
            (await calls.Get(id, ct))?.Ntt is { } link && link.Media == raw)
        {
            log.LogInformation("NTT media end {Call} generation {Generation} on {Instance}", id, link.Generation, leases.Owner);
            await Lost(id, link.Generation, ct);
        }
    }

    /// <summary>監視対象を小さい制御文書の期限で絞ります。</summary>
    /// <param name="ct">監視の停止。</param>
    /// <returns>期限切れまたは照合待ちの制御文書。</returns>
    internal IAsyncEnumerable<MediaLease> Due(CancellationToken ct) => leases.Due(ct);

    private static string Number(MediaLease lease) => lease.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static bool CanResume(CallRecord call) => call.Ended == null && call.Status is "answering" or "ntt_connecting" or "ntt_recovering" or "transferring" &&
        call.Transfers.LastOrDefault() switch
        {
            null => true,
            { Ntt.Phase: "recovering" or "returning", Result: "operator-disconnected" } => true,
            { Ntt.Phase: "recovering" or "returning", Answered: null } => true,
            { Ended: not null } => call.Status != "transferring",
            _ => false,
        };

    private MediaLease LostState(MediaLease old) => old with
    {
        Phase = "lost",
        Lost = old.Phase == "waiting" ? old.Lost ?? Now : Now,
        Due = Tick,
        Owner = null,
        Worker = null,
        Deadline = old.Phase == "waiting" && old.Lost != null ? old.Deadline : Now.AddSeconds(30),
        Retries = old.Phase == "waiting" ? old.Retries : 0,
    };

    private Task<MediaLease?> Read(string id, CancellationToken ct) => records.Read<MediaLease>(Kind, id, ct);

    private Task<MediaLease> Update(string id, Func<MediaLease, MediaLease> change, CancellationToken ct) =>
        records.Update<MediaLease>(Kind, id, old => change(old ?? throw new InvalidOperationException()), ct);

    private async Task Attach(MediaLease lease, NttLink link, CancellationToken ct)
    {
        var id = lease.Id;
        var bound = await legs.Bind(link.Media, id, null, lease.Expires, ct);
        if (bound.Result != null)
        {
            throw new InvalidDataException();
        }

        if (await Read(id, ct) is not { } latest || latest.Attempt != lease.Attempt || latest.Phase is not ("opening" or "posting"))
        {
            return;
        }

        var call = await calls.Update(
            id,
            old =>
            {
                if (!CanResume(old) || (old.Ntt != null && old.Ntt != link && old.Status != "ntt_recovering"))
                {
                    return old;
                }

                var connecting = old with { Ntt = link, Status = "ntt_connecting" };
                return old.Transfers.LastOrDefault() is { Ntt.Phase: "recovering" } item
                    ? NttTransfers.Replace(connecting, item with { Ntt = item.Ntt with { Phase = "returning", MediaEnded = false, Deadline = Now.AddSeconds(15) } })
                    : connecting;
            },
            ct);
        if (call.Ended != null)
        {
            await api.End(link.Media, ct);
            return;
        }

        if (call.Ntt != link || call.Status != "ntt_connecting")
        {
            return;
        }

        await Update(
            id,
            old => old.Attempt == lease.Attempt && old.Phase is "opening" or "posting"
            ? old with { Phase = "waiting", Due = old.TicketUntil, Worker = null } : old,
            ct);
    }
}
