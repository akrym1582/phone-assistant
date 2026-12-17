using System.Text.Json;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>音声を失ったときの照合と再参加。結果不明の要求は再送しません。</summary>
public sealed partial class NttRecovery
{
    /// <summary>同じ期限を観測したプロセスのうち一つだけが回線を操作します。</summary>
    /// <param name="snapshot">期限検索で得た制御文書。</param>
    /// <param name="ct">監視の停止。</param>
    /// <returns>今回の照合結果が保存されるまでの処理。</returns>
    internal async Task Process(MediaLease snapshot, CancellationToken ct)
    {
        if (snapshot.Due > Tick)
        {
            return;
        }

        var state = snapshot.Phase is "active" or "waiting" ? LostState(snapshot) : snapshot;
        var locked = state with { Worker = Guid.NewGuid().ToString("N"), Due = Tick + 20000 };
        if (await Change(snapshot, locked, ct) == null)
        {
            return;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(16));
        try
        {
            await Reconcile(locked, budget.Token);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("NTT reconciliation {Call} generation {Generation} {Error}", state.Id, state.Generation, e.GetType().Name);
            await Delay(locked, ct);
        }
    }

    private static HashSet<string> Members(JsonElement room) =>
        room.GetProperty("participants").EnumerateArray().Where(p => p.Text("state") != "LEFT")
            .Select(p => p.Text("callId")).ToHashSet(StringComparer.Ordinal);

    private async Task Reconcile(MediaLease lease, CancellationToken ct)
    {
        var call = await calls.Get(lease.Id, ct);
        if (call == null)
        {
            await Retire(lease, ct);
            return;
        }

        var id = call.Id;
        var parent = id[2..];
        var last = call.Transfers.LastOrDefault();
        if (call.Ended != null || !await Active(parent, ct))
        {
            await Finish(call, lease, ct);
            return;
        }

        if (lease.Phase == "alert")
        {
            await Change(lease, lease with { Due = Tick + 60000, Worker = null }, ct);
            return;
        }

        if (last is { Answered: not null, Ended: null } || call.Status is "human_connected" or "web_connected")
        {
            // 接続した部署の終話監視は転送処理が引き継ぎます。
            await Retire(lease, ct);
            return;
        }

        if (last?.Ntt is { Phase: "recovering", Destination: { } destination } &&
            (await records.Read<NttLeg>("nttleg", destination, ct))?.Answered != null)
        {
            await Alert(lease, ct);
            return;
        }

        if (last is { Ntt: { Phase: not ("done" or "recovering") } transfer })
        {
            if (transfer.Phase == "alert")
            {
                await Alert(lease, ct);
                return;
            }

            await calls.Update(
                id,
                old => old.Transfers.LastOrDefault() == last && !transfer.MediaEnded
                    ? old with { Transfers = [.. old.Transfers.SkipLast(1), last with { Ntt = transfer with { MediaEnded = true } }] } : old,
                ct);
            await Change(lease, lease with { Due = Tick + 1000, Worker = null }, ct);
            return;
        }

        if (lease.Phase == "opening" && call.Ntt == null && CanResume(call))
        {
            var conference = (await api.Inspect(parent, ct)).Text("conferenceId");
            if (string.IsNullOrEmpty(conference))
            {
                await Delay(lease, ct);
                return;
            }

            await ResolvePost(lease, call, new(conference, string.Empty), ct);
            return;
        }

        if (call.Ntt is not { } link || !CanResume(call))
        {
            await Delay(lease, ct);
            return;
        }

        if (lease.Phase == "posting")
        {
            await ResolvePost(lease, call, link, ct);
            return;
        }

        if (lease.Phase == "opening")
        {
            await Attach(lease, link, ct);
            return;
        }

        if (lease.Phase == "ending")
        {
            if (await SafeRoom(call, link, false, ct))
            {
                await api.End(parent, ct);
                await Finish(call, lease, ct);
            }
            else
            {
                await Alert(lease, ct);
            }

            return;
        }

        var frozen = await calls.Update(id, old => Freeze(old, link), ct);
        if (frozen.Status != "ntt_recovering" || frozen.Ended != null || frozen.Ntt != link || !CanResume(frozen))
        {
            await Delay(lease, ct);
            return;
        }

        if (!await SafeRoom(frozen, link, null, ct))
        {
            await Delay(lease, ct);
            return;
        }

        if (await Active(link.Media, ct))
        {
            if (!options.NttCpaasRecoveryEnabled)
            {
                await Alert(lease, ct);
                return;
            }

            await api.Silence(link, true, ct);
            await api.End(link.Media, ct);
            if (await Active(link.Media, ct))
            {
                await Delay(lease, ct);
                return;
            }
        }

        if (!await SafeRoom(frozen, link, false, ct) || !await Active(parent, ct))
        {
            await Delay(lease, ct);
            return;
        }

        if (lease.Deadline <= Now || lease.Retries >= 2 || !options.NttCpaasRecoveryEnabled)
        {
            if (!options.NttCpaasRecoveryEnabled && lease.Deadline > Now)
            {
                await Delay(lease, ct);
                return;
            }

            var ending = lease with { Phase = "ending", Due = Tick + 6500, Worker = null };
            if (await Change(lease, ending, ct) != null)
            {
                await api.Send(id, "say", new { text = "接続できませんでした。恐れ入りますが、もう一度お電話ください。", language = "ja" }, ct);
            }

            return;
        }

        var posting = lease with
        {
            Generation = lease.Generation + 1,
            Attempt = Guid.NewGuid().ToString("N"),
            Phase = "posting",
            Owner = null,
            Worker = null,
            Retries = lease.Retries + 1,
            TicketUntil = Math.Min(lease.Deadline.ToUnixTimeMilliseconds(), Tick + 15000),
            Due = Tick + 5500,
        };
        if (await Change(lease, posting, ct) == null)
        {
            return;
        }

        try
        {
            var added = await api.Connect(posting, link.Conference, ct);
            if (added.Media == link.Media)
            {
                throw new InvalidDataException();
            }

            await Attach(posting, added, ct);
        }
        catch (HttpRequestException e) when ((int?)e.StatusCode is >= 400 and < 500 and not 408)
        {
            await Change(posting, posting with { Phase = "lost", Due = Tick + 2000 }, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("NTT addition uncertain {Call} generation {Generation} {Error}", id, posting.Generation, e.GetType().Name);
        }
    }

    private CallRecord Freeze(CallRecord call, NttLink link)
    {
        if (call.Ntt != link || !CanResume(call) || call.Status == "ntt_recovering")
        {
            return call;
        }

        var at = Now;
        var segment = call.Segments.LastOrDefault();
        return call with
        {
            Status = "ntt_recovering",
            Partial = true,
            Segments = [.. call.Segments.Select(s => s.Ended == null ? s with { Ended = at } : s)],
            AiSessions = [.. call.AiSessions.Select(s => s.Ended == null ? s with { Ended = at } : s)],
            Disconnects = [.. call.Disconnects, new(segment?.Id ?? string.Empty, "ntt", at, "media_lost")],
        };
    }

    private async Task ResolvePost(MediaLease lease, CallRecord call, NttLink link, CancellationToken ct)
    {
        var room = await api.Conference(link, ct);
        var others = Members(room).Where(raw => raw != call.Id[2..]).ToArray();
        if (room.Text("id") == link.Conference && others.Length == 1 && Members(room).Contains(call.Id[2..]))
        {
            var raw = others[0];
            var child = await api.Inspect(raw, ct);
            if (child.TryGetProperty("customData", out var data) && data.Text("attemptId") == lease.Attempt &&
                data.Text("generation") == Number(lease) && data.Text("historyId") == call.Id &&
                child.GetProperty("endpoint").Text("type") == "WEBSOCKET")
            {
                await Attach(lease, new(link.Conference, raw, Number(lease)), ct);
                return;
            }
        }

        await Delay(lease, ct);
    }

    private async Task<bool> SafeRoom(CallRecord call, NttLink link, bool? media, CancellationToken ct)
    {
        var room = await api.Conference(link, ct);
        if (room.Text("id") != link.Conference ||
            room.GetProperty("participants").EnumerateArray().Any(p => p.Text("state") is not ("LEFT" or "JOINED")))
        {
            return false;
        }

        var members = Members(room);
        var parent = call.Id[2..];
        return members.Contains(parent) && members.All(id => id == parent || id == link.Media) &&
            (media == null || members.Contains(link.Media) == media);
    }

    private async Task<bool> Active(string raw, CancellationToken ct)
    {
        try
        {
            var call = await api.Inspect(raw, ct);
            return call.Text("state") switch
            {
                "ESTABLISHED" => true,
                "FINISHED" or "FAILED" or "CANCELLED" or "BUSY" or "NO_ANSWER" => false,
                _ => throw new InvalidDataException(),
            };
        }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private async Task Finish(CallRecord call, MediaLease lease, CancellationToken ct)
    {
        await calls.Update(
            call.Id,
            old => old.Ended != null ? old : old with
            {
                Ended = Now,
                Status = old.Transfers.LastOrDefault()?.Answered != null ? "transferred" : "interrupted",
                Partial = true,
                Segments = [.. old.Segments.Select(s => s.Ended == null ? s with { Ended = Now } : s)],
            },
            ct);
        if (call.Ntt != null && call.Transfers.LastOrDefault() is not { Ntt.Phase: not "done" })
        {
            await api.End(call.Ntt.Media, ct);
        }

        await Retire(lease, ct);
    }

    private async Task Delay(MediaLease lease, CancellationToken ct)
    {
        if (lease.Deadline <= Now && lease.Phase != "alert")
        {
            await Alert(lease, ct);
            return;
        }

        await Change(lease, lease with { Due = Tick + 1000, Worker = null }, ct);
    }

    private async Task Alert(MediaLease lease, CancellationToken ct)
    {
        if (await Change(lease, lease with { Phase = "alert", Due = Tick + 60000, Worker = null }, ct) != null)
        {
            await calls.Update(lease.Id, old => CanResume(old) ? old with { Status = "ntt_alert" } : old, ct);
            log.LogError("NTT recovery requires investigation {Call} generation {Generation}", lease.Id, lease.Generation);
        }
    }

    private Task<MediaLease?> Retire(MediaLease lease, CancellationToken ct) =>
        Change(lease, lease with { Phase = "closed", Due = long.MaxValue, Owner = null, Worker = null }, ct);
}
