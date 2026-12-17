using Microsoft.Azure.Cosmos;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using Twilio.TwiML;
using Say = Twilio.TwiML.Voice.Say;

namespace PhoneAssistant.Services;

/// <summary>Twilio が同一着信の TwiML を継続している場合にだけ、新しい音声接続を許可します。</summary>
/// <param name="calls">着信・転送の状態と世代をまとめて更新する保存先。</param>
/// <param name="records">音声の担当権だけを更新する保存先。</param>
/// <param name="phone">着信の署名と音声応答の生成元。</param>
/// <param name="options">新しい再接続の許可。</param>
/// <param name="clock">接続期限の判定に使う時計。</param>
/// <param name="log">履歴と世代による調査用の記録。</param>
public sealed class TwilioRecovery(Calls calls, IRecords records, Telephony phone, PhoneOptions options,
    TimeProvider clock, ILogger<TwilioRecovery> log) : BackgroundService
{
    private const string Kind = "twiliolease";
    private readonly string owner = Guid.NewGuid().ToString("N");

    /// <summary>Gets a value indicating whether Twilio requires a single-use ticket. 無効時だけ従来の接続を許可します。</summary>
    internal bool Enabled => options.TwilioRecoveryEnabled;

    private DateTimeOffset Now => clock.GetUtcNow();

    /// <summary>初回案内または部署不通の案内を伴う音声接続を予約します。</summary>
    /// <param name="id">着信の識別子。</param>
    /// <param name="notice">音声開始前に一度だけ流す案内。</param>
    /// <param name="transfer">部署から戻る場合だけ指定する転送試行。</param>
    /// <param name="ct">Webhook の期限。</param>
    /// <returns>接続を予約できた場合だけ Stream を含む応答。</returns>
    internal async Task<VoiceResponse> Open(string id, string notice, string? transfer, CancellationToken ct)
    {
        if (!options.TwilioRecoveryEnabled)
        {
            return phone.Stream(id, notice);
        }

        var call = await calls.Update(
            id,
            old => old.Ended != null || old.Status != "starting" || old.Transfers.LastOrDefault()?.Id != transfer ||
                (old.Twilio != null && old.Twilio.Transfer == transfer)
                ? old : old with { Twilio = new((old.Twilio?.Generation ?? 0) + 1, Guid.NewGuid().ToString("N"), Now.AddMinutes(2), transfer) },
            ct);
        if (call is not { Ended: null, Status: "starting", Twilio: { } ticket } || ticket.Transfer != transfer ||
            call.Transfers.LastOrDefault()?.Id != transfer || ticket.Until <= Now)
        {
            return new();
        }

        return await Issue(call, ticket, notice, ct);
    }

    /// <summary>署名された Redirect は直前の Stream が終了して元の通話が継続している場合に届きます。</summary>
    /// <param name="id">元の着信。</param>
    /// <param name="attempt">直前の接続を照合する試行 ID。</param>
    /// <param name="ct">Webhook の期限。</param>
    /// <returns>重複・転送中は空、上限到達時は案内、復旧可能なら次の音声接続。</returns>
    internal async Task<VoiceResponse> Redirect(string id, string attempt, CancellationToken ct)
    {
        var next = Guid.NewGuid().ToString("N");
        var now = Now;
        var saved = await calls.Update(
            id,
            old =>
            {
                if (old.Ended != null || old.Twilio is not { } ticket || ticket.Attempt != attempt ||
                    (old.Status == "starting" && old.Transfers.LastOrDefault()?.Id != ticket.Transfer) ||
                    old.Status is not ("starting" or "answering" or "twilio_recovering" or "twilio_alert") ||
                    old.Transfers.LastOrDefault() is { Ended: null } or { Result: "answered" or "completed" })
                {
                    return old;
                }

                var last = old.Segments.LastOrDefault();
                var stable = last != null && last.Started >= ticket.Lost && (last.Ended ?? now) - last.Started >= TimeSpan.FromSeconds(30);
                var detected = last?.Ended ?? now;
                var lost = stable ? detected : ticket.Lost ?? (ticket.Transfer == null ? detected : now);
                var retries = stable ? 0 : ticket.Retries;
                var exhausted = !options.TwilioRecoveryEnabled || retries >= 2 || now >= lost.AddSeconds(30);
                var until = lost.AddSeconds(30) < now.AddSeconds(15) ? lost.AddSeconds(30) : now.AddSeconds(15);
                return old with
                {
                    Twilio = new(ticket.Generation + 1, next, until, ticket.Transfer, lost, retries + 1),
                    Status = exhausted ? "interrupted" : "twilio_recovering",
                    Ended = exhausted ? now : null,
                    Partial = true,
                    RecordingReady = false,
                    Segments = [.. old.Segments.Select(s => s.Ended == null ? s with { Ended = now } : s)],
                    AiSessions = [.. old.AiSessions.Select(s => s.Ended == null ? s with { Ended = now } : s)],
                    Disconnects = [.. old.Disconnects, new(last?.Id ?? string.Empty, "twilio", now, "media_lost")],
                };
            },
            ct);
        var response = new VoiceResponse();
        if (saved.Twilio?.Attempt != next)
        {
            return response;
        }

        if (saved.Ended != null)
        {
            log.LogWarning("Twilio recovery exhausted {Call} generation {Generation}", id, saved.Twilio.Generation);
            response.Say("接続できませんでした。恐れ入りますが、もう一度お電話ください。", language: Say.LanguageEnum.JaJp);
            response.Hangup();
            return response;
        }

        log.LogInformation("Twilio recovery requested {Call} generation {Generation}", id, saved.Twilio.Generation);
        return await Issue(saved, saved.Twilio, null, ct);
    }

    /// <summary>署名と世代が一致し未使用の接続を一台だけに割り当てます。</summary>
    /// <param name="call">開始イベントに対応する履歴。</param>
    /// <param name="token">署名済みのカスタムパラメーター。</param>
    /// <param name="ct">音声接続開始の期限。</param>
    /// <returns>新しい担当権。重複、失効、転送中なら空。</returns>
    internal async Task<MediaLease?> Accept(CallRecord call, string token, CancellationToken ct)
    {
        if (call.Ended != null || call.Status is not ("starting" or "twilio_recovering") ||
            call.Twilio is not { } ticket || ticket.Until <= Now || !phone.CanStream(ticket.Key(call.Id), token) ||
            call.Transfers.LastOrDefault() is { Ended: null })
        {
            return null;
        }

        var lease = new MediaLease(call.Id, ticket.Generation, ticket.Attempt, "active", Now.AddSeconds(15).ToUnixTimeMilliseconds(), ticket.Until, call.Started.AddDays(call.RetentionDays), owner, Lost: ticket.Lost);
        var saved = await records.Update<MediaLease>(
            Kind,
            call.Id,
            old => old is { Phase: "waiting" } && old.Attempt == ticket.Attempt && old.Due > Now.ToUnixTimeMilliseconds()
                ? lease : old ?? throw new InvalidOperationException(),
            ct);
        if (!ReferenceEquals(lease, saved) || ticket.Until <= Now)
        {
            return null;
        }

        log.LogInformation("Twilio media accepted {Call} generation {Generation} on {Instance}", call.Id, lease.Generation, owner);
        return lease;
    }

    /// <summary>担当を失ったプロセスの音声と外部操作を停止します。</summary>
    /// <param name="lease">開始時の音声担当権。</param>
    /// <param name="stop">音声と AI に共通の停止通知。</param>
    /// <returns>切断までの更新処理。</returns>
    internal Task Maintain(MediaLease lease, CancellationTokenSource stop) =>
        MediaRecovery.Maintain(lease, stop, clock, Renew, log);

    /// <summary>署名された親通話の終了を受けたら、次の更新で音声を停止します。</summary>
    /// <param name="call">終了を保存した通話。</param>
    /// <param name="ct">通知処理の期限。</param>
    /// <returns>終話済みの担当権を閉じる処理。</returns>
    internal async Task Close(CallRecord call, CancellationToken ct)
    {
        if (call.Twilio == null || call.Ended == null || await records.Read<MediaLease>(Kind, call.Id, ct) == null)
        {
            return;
        }

        await records.Update<MediaLease>(
            Kind,
            call.Id,
            old => old != null && old.Phase != "closed" ? old with { Phase = "closed", Due = long.MaxValue } : old ?? throw new InvalidOperationException(),
            ct);
    }

    /// <summary>期限切れを一台で照合し、回線が終了したと確認できたときだけ履歴を閉じます。</summary>
    /// <param name="lease">期限検索時の版。</param>
    /// <param name="ct">監視の停止通知。</param>
    /// <returns>照合結果の保存。</returns>
    internal async Task Check(MediaLease lease, CancellationToken ct)
    {
        if (lease.Due > Now.ToUnixTimeMilliseconds())
        {
            return;
        }

        var checking = lease with { Phase = "checking", Worker = owner, Due = Now.AddSeconds(30).ToUnixTimeMilliseconds() };
        var saved = await records.Update<MediaLease>(Kind, lease.Id, old => old == lease ? checking : old ?? throw new InvalidOperationException(), ct);
        if (!ReferenceEquals(checking, saved))
        {
            return;
        }

        var call = await calls.Get(lease.Id, ct);
        if (call is { Ended: null, Twilio: { } ticket } && ticket.Attempt == lease.Attempt)
        {
            var finished = false;
            try
            {
                finished = await phone.Finished(call.Id, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Twilio call state unknown {Call} {Error}", call.Id, e.GetType().Name);
            }

            var now = Now;
            if (!finished)
            {
                if (call.Status is "answering" or "starting" or "twilio_recovering")
                {
                    await calls.Update(
                        call.Id,
                        old => old.Ended == null && old.Twilio == ticket && old.Status == call.Status ? old with { Status = "twilio_alert" } : old,
                        ct);
                    log.LogWarning("Twilio recovery requires investigation {Call} generation {Generation}", call.Id, ticket.Generation);
                }

                return;
            }

            await calls.Update(
                call.Id,
                old => old.Ended != null || old.Twilio != ticket ? old : old with
                {
                    Ended = now,
                    Status = old.Status is "human_connected" or "transferring" ? "transfer_ended" : "interrupted",
                    Partial = true,
                    Segments = [.. old.Segments.Select(s => s.Ended == null ? s with { Ended = now } : s)],
                    AiSessions = [.. old.AiSessions.Select(s => s.Ended == null ? s with { Ended = now } : s)],
                },
                ct);
        }

        await records.Update<MediaLease>(
            Kind,
            lease.Id,
            old => old == checking ? checking with { Phase = "closed", Due = long.MaxValue } : old ?? throw new InvalidOperationException(),
            ct);
    }

    /// <summary>通知を失った場合は親通話を照会します。署名付きの継続要求がない間は通話を変更しません。</summary>
    /// <param name="stoppingToken">アプリの停止通知。</param>
    /// <returns>期限を過ぎた通話の監視。</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!phone.Configured)
            {
                continue;
            }

            try
            {
                var tick = Now.ToUnixTimeMilliseconds();
                var due = records is CosmosRecords cosmos
                    ? cosmos.Query<MediaLease>(Kind, new QueryDefinition("SELECT c.data FROM c WHERE c.data.due <= @now").WithParameter("@now", tick), stoppingToken)
                    : records.List<MediaLease>(Kind, stoppingToken).Where(item => item.Due <= tick);
                await Parallel.ForEachAsync(
                    due,
                    new ParallelOptions { CancellationToken = stoppingToken, MaxDegreeOfParallelism = 8 },
                    async (lease, ct) => await Check(lease, ct));
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Twilio media check deferred {Error}", e.GetType().Name);
            }
        }
    }

    private async Task<VoiceResponse> Issue(CallRecord call, TwilioLink ticket, string? notice, CancellationToken ct)
    {
        var waiting = new MediaLease(call.Id, ticket.Generation, ticket.Attempt, "waiting", ticket.Until.ToUnixTimeMilliseconds(), ticket.Until, call.Started.AddDays(call.RetentionDays));
        var saved = await records.Update<MediaLease>(
            Kind,
            call.Id,
            old => old == null || old.Generation < ticket.Generation ? waiting : old,
            ct);
        return saved.Phase == "waiting" && saved.Attempt == ticket.Attempt ? phone.Stream(call.Id, notice, ticket) : new();
    }

    private async Task<MediaLease?> Renew(MediaLease lease, CancellationToken ct)
    {
        var next = lease with { Due = Now.AddSeconds(15).ToUnixTimeMilliseconds() };
        var saved = await records.Update<MediaLease>(
            Kind,
            lease.Id,
            old => old == lease && old.Owner == owner && old.Due > Now.ToUnixTimeMilliseconds()
                ? next : old ?? throw new InvalidOperationException(),
            ct);
        return ReferenceEquals(next, saved) ? saved : null;
    }
}
