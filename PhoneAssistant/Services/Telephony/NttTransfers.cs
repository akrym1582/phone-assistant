using System.Text.Json;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>会議の子通話を照合し、着信を切らずに部署応答と AI への復帰を排他制御します。</summary>
/// <param name="calls">試行と接続先を保存する履歴。</param>
/// <param name="records">通話 ID ごとの通知と再起動後の作業一覧。</param>
/// <param name="api">契約先への個別操作。</param>
/// <param name="log">結果不明のまま照会期限を超えた場合の運用通知。</param>
/// <param name="signals">保存した状態を再照合するための起床先。</param>
public sealed class NttTransfers(Calls calls, IRecords records, NttCpaas api, ILogger<NttTransfers> log, TransferSignals? signals = null)
{
    private readonly NttLegStore legs = new(records);

    /// <summary>転送と復旧が同じ試行を更新するため、直近の試行以外は変更しません。</summary>
    /// <param name="call">保存直前の着信履歴。</param>
    /// <param name="item">更新後の試行。</param>
    /// <returns>対象が変わっていない場合だけ置き換えた履歴。</returns>
    internal static CallRecord Replace(CallRecord call, Transfer item) =>
        call.Transfers.LastOrDefault()?.Id == item.Id
            ? call with { Transfers = [.. call.Transfers.SkipLast(1), item] } : call;

    /// <summary>音声処理と復旧監視が同じ切断を検出しても、新しい試行に波及させません。</summary>
    /// <param name="call">保存直前の着信履歴。</param>
    /// <param name="expected">切断時に確認した試行。</param>
    /// <returns>該当する試行に切断を記録した履歴。</returns>
    internal static CallRecord MarkMediaEnded(CallRecord call, Transfer expected) =>
        expected.Ntt is { MediaEnded: false, Phase: not "done" } state && call.Transfers.LastOrDefault() == expected
            ? Replace(call, expected with { Ntt = state with { MediaEnded = true } }) : call;

    /// <summary>子通話の通知を到着順によらず照合できるよう保持します。</summary>
    /// <param name="raw">接頭辞を含まない通話 ID。</param>
    /// <param name="type">通知の種類。</param>
    /// <param name="properties">認証済みの通知内容。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    internal async Task Notify(string raw, string type, JsonElement properties, CancellationToken ct)
    {
        TransferMetrics.Mark("webhook");
        var established = type == "CALL_ESTABLISHED";
        var field = established ? "call" : "callLog";
        var data = properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(field, out var entry) ? entry : properties;
        var reason = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("errorCode", out var error) && error.ValueKind == JsonValueKind.Object
            ? error.Text("name") : data.Text("errorCode");
        var state = data.Text("state");
        var now = DateTimeOffset.UtcNow;
        var answered = established || data.Text("answerTime").Length > 0;
        var notice = new NttLeg(
            now.AddMinutes(5),
            Answered: answered ? now : null,
            Result: established ? null : Classify(state, reason),
            Reason: established ? null : reason.Length > 0 ? reason[..Math.Min(128, reason.Length)] : state);
        await legs.Notify(raw, notice, ct);

        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("customData", out var custom) &&
            custom.Text("transferId") is { } key && Guid.TryParseExact(key, "N", out _) &&
            await records.Read<Job>("nttjob", key, ct) is { } job)
        {
            await records.Update<Job>("nttjob", key, old => (old ?? job) with { Candidate = raw }, ct);
            signals?.Enqueue(key);
        }
    }

    /// <summary>音声の停止後に限り予約を発信可能にします。</summary>
    /// <param name="id">元の着信の履歴キー。</param>
    /// <param name="attempt">試行 ID。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    internal async Task Activate(string id, string attempt, CancellationToken ct)
    {
        await Schedule(id, attempt, ct);
        var saved = await TransferMetrics.Measure("ready.save", () => calls.Update(
            id,
            call => call.Transfers.LastOrDefault() is { Ntt.Phase: "reserved" } t && t.Id == attempt
            ? Replace(
                call with
                {
                    Segments = MediaRecovery.CloseOpen(call.Segments, t.Started),
                },
                t with { Ntt = t.Ntt with { Phase = "ready", Next = null } }) : call,
            ct));
        if (saved is { Ended: null } && saved.Transfers.LastOrDefault() is { Ntt.Phase: "ready" } ready && ready.Id == attempt)
        {
            signals?.Enqueue(attempt);
        }
    }

    /// <summary>同じ試行に復帰案内が重複しないよう送信権を取得します。</summary>
    /// <param name="id">元の着信の履歴キー。</param>
    /// <param name="attempt">試行 ID。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <param name="generation">復帰案内を担当できる音声接続の世代。</param>
    /// <param name="segment">待機中に交代していないことを確認する録音区間。</param>
    /// <returns>送信権を取得できた場合のみ真。</returns>
    internal async Task<bool> Claim(string id, string attempt, CancellationToken ct, string? generation = null, string? segment = null)
    {
        var claimed = false;
        await calls.Update(
            id,
            c =>
        {
            var last = c.Transfers.LastOrDefault();
            claimed = c.Ended == null && (generation == null || c.Ntt?.Generation == generation) &&
                (segment == null || c.Segments.LastOrDefault()?.Id == segment) &&
                last?.Id == attempt && (last.Answered == null || last.Result == "operator-disconnected") && last.Ntt is { Phase: "returning", Resumed: null };
            return claimed ? Replace(c with { Status = "answering" }, last! with
            {
                Ended = DateTimeOffset.UtcNow,
                Ntt = last.Ntt! with { Phase = "done", Resumed = DateTimeOffset.UtcNow },
            }) : c;
        },
            ct);
        TransferMetrics.Mark("claim", result: claimed ? "won" : "lost");
        return claimed;
    }

    /// <summary>未完了の試行を再起動後も検索可能にします。</summary>
    /// <param name="id">元の着信の履歴キー。</param>
    /// <param name="attempt">試行 ID。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>保存した作業。</returns>
    internal Task<Job> Schedule(string id, string attempt, CancellationToken ct) =>
        records.Update<Job>("nttjob", attempt, old => old ?? new(id, attempt), ct);

    /// <summary>最新の試行に対する処理権を取得し、次の状態まで進めます。</summary>
    /// <param name="job">照合対象の履歴と試行。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    internal async Task Process(Job job, CancellationToken ct)
    {
        using var span = TransferMetrics.Trace("transfer.process", job.Parent, job.Attempt);
        var call = await TransferMetrics.Measure("state.read", () => calls.Get(job.Parent, ct));
        var item = call?.Transfers.LastOrDefault();
        if (call?.Ntt is not { } link || item?.Id != job.Attempt || item.Ntt is not { } state || state.Phase == "done")
        {
            await records.Delete("nttjob", job.Attempt, ct);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (state.Next > now && (call.Ended == null || state.Failures == 0 || state.Phase == "closing"))
        {
            return;
        }

        // 通知と照会期限のどちらも来ていなければ履歴全体の再保存を避けます。
        if (call.Ended == null && state.Phase is "ringing" or "connected" &&
            state.Destination is { } waiting && now < state.Deadline)
        {
            var remote = await legs.Read(waiting, ct);
            if (remote?.Result == null && (state.Phase == "connected" ||
                (!state.MediaEnded && remote?.Answered == null && (await legs.Read(link.Media, ct))?.Result == null)))
            {
                return;
            }
        }

        if (call.Ended == null && (state.Phase == "recovering" || (state.Phase == "returning" && !state.MediaEnded && now < state.Deadline)))
        {
            return;
        }

        if (state.Phase == "alert" && state.Destination != null && call.Ended == null &&
            await legs.Read(state.Destination, ct) is null or { Answered: null, Result: null })
        {
            return;
        }

        if (state.Phase == "alert" && state.Destination == null && job.Candidate == null && (call.Ended == null || state.MediaEnded))
        {
            return;
        }

        var owned = false;
        var lease = state with { Next = now.AddSeconds(25) };
        call = await calls.Update(
            call.Id,
            old =>
        {
            owned = old.Transfers.LastOrDefault() == item;
            return owned ? Replace(old, item with { Ntt = lease }) : old;
        },
            ct);
        if (!owned)
        {
            return;
        }

        var parent = call.Id[2..];
        try
        {
            if (state.Phase is "posting" or "alert" && state.Destination == null)
            {
                if (call.Ended != null && !state.MediaEnded)
                {
                    await api.End(link.Media, ct);
                    state = state with { MediaEnded = true };
                }

                var recovered = await Locate(link, parent, item, job.Candidate, ct);
                await Save(state with { Phase = "ringing", Destination = recovered }, "dialing");
                return;
            }

            if (call.Ended != null || state.Phase == "closing")
            {
                if (state.Phase != "connected" && !state.MediaEnded && (await legs.Read(link.Media, ct))?.Result == null)
                {
                    await api.End(link.Media, ct);
                }

                if (call.Ended == null)
                {
                    await api.End(parent, ct);
                }
                else if (state.Destination is { } child && (await legs.Read(child, ct))?.Result == null)
                {
                    await api.End(child, ct);
                }

                await Save(state with { Phase = "done" }, item.Answered != null ? "completed" : "canceled", finish: true);
                return;
            }

            switch (state.Phase)
            {
                case "reserved":
                    await Save(now < state.Deadline ? state : state with { Phase = "resume" }, now < state.Deadline ? "dialing" : "failed");
                    return;
                case "ready":
                    TransferMetrics.Mark("ready.process");
                    try
                    {
                        await TransferMetrics.Measure("mute", async () =>
                        {
                            await api.Silence(link, true, ct);
                            return true;
                        });
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        await Save(state with { Phase = "resume", Reason = "mute_failed" }, "failed");
                        return;
                    }

                    var posting = state with { Phase = "posting", Deadline = DateTimeOffset.UtcNow.AddSeconds(20), Next = lease.Next };
                    var saved = await Save(posting, "dialing", keepLease: true);
                    if (saved.Ended != null || saved.Transfers.LastOrDefault()?.Ntt != posting)
                    {
                        return;
                    }

                    state = posting;
                    lease = posting;
                    try
                    {
                        var destination = await TransferMetrics.Measure("dial", () => api.Dial(link, item, ct));
                        ValidateChild(destination, parent, link);
                        await Save(state with { Phase = "ringing", Destination = destination }, "dialing");
                    }
                    catch (HttpRequestException e) when ((int?)e.StatusCode is >= 400 and < 500 and not 408)
                    {
                        await Save(state with { Phase = "resume", Reason = e.StatusCode.ToString() }, "failed");
                    }

                    return;
                case "resume":
                    if (state.Destination is { } prior && (await legs.Read(prior, ct))?.Answered is { } lateAnswer)
                    {
                        await Save(state with { Phase = "closing" }, "completed", lateAnswer);
                        return;
                    }

                    if (!await TransferMetrics.Measure("state.inspect", () => api.Active(parent, ct)))
                    {
                        await Save(state with { Phase = "closing" }, "canceled", parentEnded: true);
                        return;
                    }

                    if (state.MediaEnded || (await legs.Read(link.Media, ct))?.Result != null || !await TransferMetrics.Measure("state.inspect", () => api.Active(link.Media, ct)))
                    {
                        await Save(state with { Phase = "recovering", MediaEnded = true }, item.Result);
                        return;
                    }

                    await api.Silence(link, false, ct);
                    await Save(state with { Phase = "returning", Deadline = now.AddSeconds(15) }, item.Result);
                    return;
                case "returning":
                    await Save(state with { Phase = "recovering", MediaEnded = true }, item.Result);
                    return;
            }

            var raw = state.Destination ?? throw new InvalidDataException();
            var leg = await legs.Bind(raw, call.Id, item.Id, DateTimeOffset.UtcNow.AddDays(1), ct);
            var answer = item.Answered ?? leg.Answered;
            var result = leg.Result;
            var reason = leg.Reason;
            var lostMedia = item.Answered == null && (state.MediaEnded || (await legs.Read(link.Media, ct))?.Result != null);
            if (lostMedia && !await TransferMetrics.Measure("state.inspect", () => api.Active(parent, ct)))
            {
                await Save(state with { Phase = "closing" }, "canceled", parentEnded: true);
                return;
            }

            if (result == null && (now >= state.Deadline || state.Phase == "canceling" || lostMedia) &&
                (item.Answered != null || answer == null))
            {
                var remote = await api.Inspect(raw, ct);
                var status = remote.Text("state");
                if (status == "ESTABLISHED" || remote.Text("answerTime").Length > 0)
                {
                    answer ??= now;
                }

                if (NttCpaas.Terminal(status))
                {
                    result = Classify(status, string.Empty);
                    reason = status;
                }
                else if (answer == null && now >= state.Deadline)
                {
                    if (status is not ("CALLING" or "RINGING" or "PRE_ESTABLISHED") || state.Phase == "canceling")
                    {
                        throw new InvalidDataException();
                    }

                    if ((await legs.Read(raw, ct))?.Answered != null)
                    {
                        await Save(state, "dialing");
                        return;
                    }

                    await api.End(raw, ct);
                    await Save(state with { Phase = "canceling" }, "uncertain");
                    return;
                }
            }

            if (answer != null)
            {
                if (item.Answered == null && !await TransferMetrics.Measure("state.inspect", () => api.Active(parent, ct)))
                {
                    await Save(state with { Phase = "closing" }, "canceled", parentEnded: true);
                    return;
                }

                if (result != null)
                {
                    if (item.WebIdentity != null && !item.HangupRequested && await api.Active(parent, ct))
                    {
                        await Save(state with { Phase = "recovering", Destination = null, MediaEnded = true }, "operator-disconnected", answer);
                    }
                    else
                    {
                        await Save(state with { Phase = "closing", Reason = reason }, "completed", answer);
                    }

                    return;
                }

                if (state.Phase != "connected")
                {
                    if (state.Phase != "answered")
                    {
                        var answered = state with { Phase = "answered", Next = lease.Next };
                        var saved = await Save(answered, "answered", answer, keepLease: true);
                        if (saved.Transfers.LastOrDefault()?.Ntt?.Phase != "answered")
                        {
                            return;
                        }

                        lease = state = answered;
                        item = saved.Transfers.Last();
                    }

                    if ((await legs.Read(link.Media, ct))?.Result == null)
                    {
                        await api.End(link.Media, ct);
                    }

                    await Save(state with { Phase = "connected", Deadline = now.AddSeconds(15), MediaEnded = true }, "answered", answer);
                }
                else if (now >= state.Deadline)
                {
                    await Save(state with { Deadline = now.AddSeconds(15) }, "answered", answer, parentEnded: !await TransferMetrics.Measure("state.inspect", () => api.Active(parent, ct)));
                }
                else
                {
                    await Save(state, "answered", answer);
                }

                return;
            }

            if (result != null)
            {
                await Save(state with { Phase = "resume", Reason = reason }, state.Phase == "canceling" ? "no-answer" : result);
                return;
            }

            await Save(state, item.Result);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            var count = state.Failures + 1;
            var alert = count >= 6;
            if (count == 6)
            {
                log.LogError("NTT transfer requires investigation for {Call}/{Attempt}: {Error}", call.Id, item.Id, e.GetType().Name);
            }

            await Save(
                state with
                {
                    Failures = count,
                    Next = now.AddSeconds(alert ? 60 : Math.Min(count, 4)),
                    Phase = alert && state.Phase is "posting" or "ringing" or "canceling" ? "alert" : state.Phase,
                },
                item.Answered != null || state.Phase is "resume" or "recovering" ? item.Result : "uncertain",
                keepLease: true);
        }

        async Task<CallRecord> Save(
            NttAttempt updated,
            string result,
            DateTimeOffset? answered = null,
            bool finish = false,
            bool parentEnded = false,
            bool keepLease = false)
        {
            var stored = await TransferMetrics.Measure(updated.Phase == "posting" ? "posting.save" : "result.save", () => calls.Update(
                call.Id,
                old =>
                {
                    var last = old.Transfers.LastOrDefault();
                    if (last?.Id != item.Id || last.Ntt == null || last.Ntt.Next != lease.Next || last.Ntt.Phase != lease.Phase)
                    {
                        return old;
                    }

                    var ended = old.Ended ?? (finish || parentEnded ? DateTimeOffset.UtcNow : (DateTimeOffset?)null);
                    var status = ended != null ? (last.Answered != null || answered != null ? "transferred" : old.Ended != null ? old.Status : "completed")
                        : result == "operator-disconnected" ? "transferring"
                        : answered != null ? last.WebIdentity != null ? "web_connected" : "human_connected" : old.Status;
                    var segments = CallTools.BrowserSegments(old, last, last.Answered ?? answered, result == "operator-disconnected" ? now : ended);
                    var clean = keepLease ? updated : updated with { Next = default, Failures = 0 };
                    return Replace(old with { Status = status, Ended = ended, Segments = segments }, last with
                    {
                        Ntt = clean with { MediaEnded = clean.MediaEnded || last.Ntt.MediaEnded },
                        Answered = last.Answered ?? answered,
                        Result = result,
                        Ended = finish ? ended : last.Ended,
                    });
                },
                ct));
            if (stored.Transfers.LastOrDefault() is { Ntt: { } actual } latest &&
                latest.Id == item.Id && actual.Phase == updated.Phase && !keepLease)
            {
                if (actual.Phase == "returning")
                {
                    signals?.Returning(item.Id);
                }
                else if (actual.Phase == "resume")
                {
                    signals?.Enqueue(item.Id);
                }
            }

            return stored;
        }
    }

    private static void ValidateChild(string raw, string parent, NttLink link)
    {
        if (raw == parent || raw == link.Media || !NttCpaas.IsHistoryId("NT" + raw))
        {
            throw new InvalidDataException();
        }
    }

    private static string Classify(string state, string reason)
    {
        var text = (state + " " + reason).ToUpperInvariant();
        return text.Contains("BUSY", StringComparison.Ordinal) ? "busy" :
            text.Contains("NO_ANSWER", StringComparison.Ordinal) || text.Contains("TIMEOUT", StringComparison.Ordinal) ? "no-answer" :
            text.Contains("REJECT", StringComparison.Ordinal) || text.Contains("DECLIN", StringComparison.Ordinal) ? "rejected" : "failed";
    }

    private async Task<string> Locate(NttLink link, string parent, Transfer item, string? candidate, CancellationToken ct)
    {
        if (candidate != null)
        {
            ValidateChild(candidate, parent, link);
            return candidate;
        }

        var conference = await api.Conference(link, ct);
        foreach (var participant in conference.GetProperty("participants").EnumerateArray())
        {
            var raw = participant.Text("callId");
            if (raw == parent || raw == link.Media)
            {
                continue;
            }

            ValidateChild(raw, parent, link);
            var child = await api.Inspect(raw, ct);
            if (child.TryGetProperty("customData", out var data) && data.Text("transferId") == item.Id)
            {
                return raw;
            }
        }

        throw new InvalidDataException();
    }

    /// <summary>後続処理が必要な転送試行を識別します。</summary>
    /// <param name="Parent">着信の履歴キー。</param>
    /// <param name="Attempt">転送試行 ID。</param>
    /// <param name="Candidate">先着通知から得た部署側の通話 ID。</param>
    internal sealed record Job(string Parent, string Attempt, string? Candidate = null);
}
