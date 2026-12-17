using System.Security.Cryptography;
using System.Text;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>自動転送と手動介入を同じ着信キーで競合させます。通知の順序で勝者は決めません。</summary>
public sealed partial class OperatorDesk
{
    private const string LeaseKind = "operatorLease";
    private const string PresenceKind = "operatorPresence";
    private const string SlotKind = "operatorSlot";

    /// <summary>待機開始時に先行した着信も再取得します。</summary>
    /// <param name="connection">SignalR の接続 ID。</param>
    /// <param name="user">認証済みの担当者。</param>
    /// <param name="enabled">待機を開始する場合は真。</param>
    /// <param name="departments">最新の所属部署。</param>
    /// <param name="ct">受信の中止。</param>
    /// <returns>待機が許可された部署。</returns>
    internal async Task<string[]> SetWaiting(string connection, string user, bool enabled, string[] departments, CancellationToken ct)
    {
        var accepted = Wait(connection, user, enabled && !options.OperatorDrain, departments);
        if (options.DistributedReceptionEnabled)
        {
            await Advertise(ct);
            Changed();
        }

        return accepted;
    }

    /// <summary>同一通話の別担当と別通話の同一担当を排他します。</summary>
    /// <param name="id">発行済みの転送試行。</param>
    /// <param name="connection">受話操作をした接続 ID。</param>
    /// <param name="user">認証済みの担当者。</param>
    /// <param name="departments">最新の所属部署。</param>
    /// <param name="ct">受信の中止。</param>
    /// <returns>確保できた場合だけ返す一回限りの秘密値。</returns>
    internal async Task<string?> Claim(string id, string connection, string user, string[] departments, CancellationToken ct)
    {
        if (options.OperatorDrain)
        {
            return null;
        }

        if (!options.DistributedReceptionEnabled)
        {
            return Accept(id, connection, user, departments);
        }

        if (await Find(id, ct) is not { User: null, Manual: false } seat || !departments.Contains(seat.Department))
        {
            return null;
        }

        lock (gate)
        {
            if (waiting.GetValueOrDefault(connection) != user)
            {
                return null;
            }
        }

        var ticket = NewTicket();
        var next = seat with { User = user, Hash = Hash(ticket) };
        return await Reserve(next, seat, ct) ? ticket : null;
    }

    /// <summary>担当者がほかのインスタンスに接続していても、電話側が生存中か確認します。</summary>
    /// <param name="call">着信の履歴キー。</param>
    /// <param name="ct">受信の中止。</param>
    /// <returns>新しい受話を試行できる場合は真。</returns>
    internal async Task<bool> CanTake(string call, CancellationToken ct) =>
        !options.OperatorDrain && (options.DistributedReceptionEnabled
            ? CallProviders.IsCallId(call) && await Locate(call, ct) != null && !Active(await records.Read<OperatorLease>(LeaseKind, call, ct))
            : Available(call));

    /// <summary>手動受話時も自動転送と同じキーで一人だけ確保します。</summary>
    /// <param name="call">着信の履歴キー。</param>
    /// <param name="department">所属を確認した部署。</param>
    /// <param name="user">認証済みの担当者。</param>
    /// <param name="ct">受信の中止。</param>
    /// <returns>成功した試行または空。</returns>
    internal async Task<Offer?> TakeShared(string call, string department, string user, CancellationToken ct)
    {
        if (!options.DistributedReceptionEnabled)
        {
            return Take(call, department, user);
        }

        if (options.OperatorDrain || !CallProviders.IsCallId(call) || await Locate(call, ct) is not { } origin)
        {
            return null;
        }

        var offer = new Offer(Guid.NewGuid().ToString("N"), department, Now.AddSeconds(20)) { User = user, Ticket = NewTicket(), Call = call };
        var seat = new OperatorLease(call, offer.Id, origin.Instance, origin.Calls[call], department, department, string.Empty, true, offer.Expires, Random.Shared.Next(options.OperatorRelayUrls.Length), User: user, Hash: Hash(offer.Ticket));
        return await Reserve(seat, null, ct) ? offer : null;
    }

    /// <summary>通信断後に同じ担当者へ期限付きの再接続権を一度だけ発行します。</summary>
    /// <param name="id">再開する試行。</param>
    /// <param name="user">認証済みの担当者。</param>
    /// <param name="ct">受信の中止。</param>
    /// <returns>再接続できる場合のみ新規チケット。</returns>
    internal async Task<string?> Reconnect(string id, string user, CancellationToken ct)
    {
        if (!options.DistributedReceptionEnabled || await Find(id, ct) is not { Connected: > 0, Hash: null } seat ||
            seat.User != user || (seat.Client != null && seat.Heartbeat > Now.AddSeconds(-5)) ||
            !(await Departments(user, ct)).Contains(seat.Department))
        {
            return null;
        }

        var ticket = NewTicket();
        var next = (seat.Client == null ? seat : Next(seat)) with { Client = null, Hash = Hash(ticket) };
        return await Change(seat, next, ct) ? ticket : null;
    }

    private static bool Active(OperatorLease? seat) => seat is { Closed: false } && seat.Expires > Now;

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string NewTicket() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private OperatorLease Next(OperatorLease seat) =>
        seat with { Generation = seat.Generation + 1, Node = (seat.Node + 1) % options.OperatorRelayUrls.Length };

    private async Task<OperatorPresence?> Locate(string call, CancellationToken ct) =>
        await records.List<OperatorPresence>(PresenceKind, ct)
            .Where(p => p.Expires > Now && p.Calls.ContainsKey(call))
            .OrderByDescending(p => p.Expires).FirstOrDefaultAsync(ct);

    private async Task<OperatorLease?> Find(string attempt, CancellationToken ct)
    {
        if (!Guid.TryParseExact(attempt, "N", out _))
        {
            return null;
        }

        return await records.List<OperatorLease>(LeaseKind, ct).FirstOrDefaultAsync(s => Active(s) && s.Attempt == attempt, ct);
    }

    private async Task<Offer?> InviteShared(string call, Offer offer, string[] members, string label, string purpose, CancellationToken ct)
    {
        if (!await records.List<OperatorPresence>(PresenceKind, ct).AnyAsync(
            p => p.Expires > Now && p.Users.Any(user => members.Contains(user, StringComparer.OrdinalIgnoreCase)), ct))
        {
            return null;
        }

        string? media;
        lock (gate)
        {
            media = generations.GetValueOrDefault(call);
            offer.Call = call;
            offers.Add(offer.Id, offer);
        }

        var seat = new OperatorLease(call, offer.Id, instance, media, offer.Department, label, purpose, false, offer.Expires, Random.Shared.Next(options.OperatorRelayUrls.Length));
        try
        {
            if (await Change(null, seat, ct))
            {
                return offer;
            }
        }
        catch
        {
            await Finish(offer);
            throw;
        }

        lock (gate)
        {
            offers.Remove(offer.Id);
        }

        return null;
    }

    private async Task<bool> Reserve(OperatorLease next, OperatorLease? expected, CancellationToken ct)
    {
        var slot = new OperatorSlot(next.Attempt, next.Expires.AddSeconds(12));
        var saved = await records.Update<OperatorSlot>(SlotKind, Hash(next.User!), old => old == null || old.Expires <= Now ? slot : old, ct);
        if (!ReferenceEquals(saved, slot))
        {
            return false;
        }

        if (await Change(expected, next, ct))
        {
            return true;
        }

        await Free(next, ct);
        return false;
    }

    private async Task<bool> Change(OperatorLease? expected, OperatorLease next, CancellationToken ct, bool notify = true)
    {
        var saved = await records.Update<OperatorLease>(
            LeaseKind,
            next.Call,
            old => (expected == null ? !Active(old) : old == expected && Active(old)) && next.Expires > Now
                ? next : old ?? next with { Closed = true, Hash = null, Expires = Now },
            ct);
        var won = ReferenceEquals(next, saved);
        if (won && notify)
        {
            Changed();
        }

        return won;
    }

    private async Task Free(OperatorLease seat, CancellationToken ct)
    {
        if (seat.User != null)
        {
            await records.Update<OperatorSlot>(
                SlotKind,
                Hash(seat.User),
                old => old != null && old.Attempt != seat.Attempt ? old : new(seat.Attempt, Now),
                ct);
        }
    }

    private async Task Release(string call, string attempt, CancellationToken ct)
    {
        var seat = await records.Update<OperatorLease>(
            LeaseKind,
            call,
            old => old?.Attempt == attempt && old.Owner == instance
                ? old with { Closed = true, Hash = null, Expires = Now.AddSeconds(1) }
                : old ?? new(call, attempt, instance, null, string.Empty, string.Empty, string.Empty, false, Now, 0, Closed: true),
            ct);
        if (seat.Attempt == attempt && seat.Closed)
        {
            await Free(seat, ct);
            Changed();
        }
    }
}
