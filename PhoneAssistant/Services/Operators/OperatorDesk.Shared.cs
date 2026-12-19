using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>通知は照合を早めるだけに使い、通知のない再起動後にも保存先から状態を取得します。</summary>
public sealed partial class OperatorDesk
{
    private readonly string instance = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, string?> generations = [];
    private readonly Dictionary<string, Offer> browsers = [];

    // 待機世代は gate で保護し、配送履歴は照合ループだけが読み書きする。
    private readonly Dictionary<string, long> waitingEpochs = [];
    private readonly Dictionary<string, Dictionary<string, (long Epoch, bool Delivered)>> notified = [];
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(1);
    private readonly SemaphoreSlim publishing = new(1);
    private DateTimeOffset advertiseAt;
    private bool advertised;
    private long nextWaitingEpoch;

    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    /// <summary>共有状態を一回照合します。配送履歴を保護するため、並行して呼び出さないでください。</summary>
    /// <param name="ct">照合の中止。</param>
    /// <returns>通知と受電権の照合が完了するタスク。</returns>
    internal async Task Sync(CancellationToken ct)
    {
        bool hasListeners;
        Offer[] endpoints;
        lock (gate)
        {
            if (waiting.Count + offers.Count + relays.Count + browsers.Count + notified.Count == 0)
            {
                return;
            }

            hasListeners = waiting.Count > 0;
            endpoints = [.. offers.Values.Concat(browsers.Values).Distinct()];
        }

        var seats = await records.List<OperatorLease>(LeaseKind, ct).Where(Active).ToArrayAsync(ct);
        foreach (var endpoint in endpoints)
        {
            var active = Array.Find(seats, s => s.Attempt == endpoint.Id);
            if (active == null || (active.Owner != instance && active.Client != instance))
            {
                // 保存中の招待を失効扱いにしないよう、確保前の試行は呼出期限で解放します。
                if (endpoint.Generation != 0 || endpoint.Expires <= Now)
                {
                    EndSession(endpoint);
                }

                continue;
            }

            endpoint.Arm(active.Expires);
        }

        foreach (var entry in notified.ToArray())
        {
            if (!seats.Any(s => s.Attempt == entry.Key && s.User == null))
            {
                await hub.Clients.Clients([.. entry.Value.Keys]).SendAsync("Dismiss", entry.Key, ct);
                notified.Remove(entry.Key);
            }
        }

        foreach (var seat in seats)
        {
            if (seat.User == null && !seat.Manual && !options.OperatorDrain &&
                (hasListeners || notified.ContainsKey(seat.Attempt)))
            {
                await Broadcast(seat, ct);
            }

            if (seat.Owner == instance && seat.User != null)
            {
                await Serve(seat, ct);
            }

            if (seat.Client == instance && seat.Owner != instance)
            {
                Offer? client;
                lock (gate)
                {
                    client = browsers.GetValueOrDefault(seat.Attempt);
                }

                if (client != null && !client.Closed.IsCancellationRequested)
                {
                    await Pair(client, seat, false, ct);
                    if (seat.Heartbeat <= Now.AddSeconds(-2))
                    {
                        await Change(seat, seat with { Heartbeat = Now }, ct, notify: false);
                    }
                }
            }
        }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.DistributedReceptionEnabled)
        {
            return;
        }

        if (signals == null || relay == null || options.OperatorRelayUrls.Length == 0)
        {
            throw new InvalidOperationException("分散受電には専用の音声中継と制御通知が必要です。");
        }

        _ = RelayProtocol.Key(options.OperatorRelayKey);
        signals.Wake += OnSignal;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                using var cycle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cycle.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    var triggered = wake.Reader.TryRead(out var dirty);
                    if ((triggered && dirty) || Now >= advertiseAt)
                    {
                        await Advertise(cycle.Token);
                    }

                    await Sync(cycle.Token);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    log.LogWarning("Operator reconciliation deferred {Error}", error.GetType().Name);
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(500));
                await ((Task)wake.Reader.WaitToReadAsync(timeout.Token).AsTask()).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            signals.Wake -= OnSignal;
        }
    }

    private static void EndSession(Offer offer)
    {
        offer.End.TrySetResult("operator-disconnected");
        offer.Closed.Cancel();
        offer.Bridge?.Cancel();
    }

    private void OnSignal(string id)
    {
        if (id == "desk")
        {
            wake.Writer.TryWrite(false);
        }
    }

    private void Changed()
    {
        if (options.DistributedReceptionEnabled)
        {
            wake.Writer.TryWrite(true);
            signals?.Publish("desk");
        }
    }

    private async Task Advertise(CancellationToken ct)
    {
        await publishing.WaitAsync(ct);
        try
        {
            OperatorPresence presence;
            lock (gate)
            {
                presence = new(instance, [.. waiting.Values.Distinct()], new(generations), Now.AddSeconds(9));
            }

            var active = !options.OperatorDrain && (presence.Users.Length > 0 || presence.Calls.Count > 0);
            if (active || advertised)
            {
                await records.Update<OperatorPresence>(PresenceKind, instance, _ => active ? presence : presence with { Expires = Now }, ct);
                advertised = active;
            }

            advertiseAt = Now.AddSeconds(3);
        }
        finally
        {
            publishing.Release();
        }
    }

    private async Task Broadcast(OperatorLease seat, CancellationToken ct)
    {
        var members = Members((await settings.Current(ct)).Settings.Departments
            .FirstOrDefault(d => d.WebReception && d.Id == seat.Department));
        if (!Active(seat))
        {
            return;
        }

        Dictionary<string, long> eligible;
        lock (gate)
        {
            eligible = waiting.Where(l => members.Contains(l.Value, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(l => l.Key, l => waitingEpochs[l.Key]);
        }

        if (!notified.TryGetValue(seat.Attempt, out var sent))
        {
            sent = [];
            notified.Add(seat.Attempt, sent);
        }

        // 待機解除または所属変更が反映された画面から取り下げる。
        var removed = sent.Keys.Where(connection => !eligible.ContainsKey(connection)).ToArray();
        if (removed.Length > 0)
        {
            await hub.Clients.Clients(removed).SendAsync("Dismiss", seat.Attempt, ct);
            foreach (var connection in removed)
            {
                sent.Remove(connection);
            }
        }

        KeyValuePair<string, long>[] targets;
        lock (gate)
        {
            // 設定取得・Dismiss の await 中に変わった世代へ旧通知を送らない。
            targets = eligible.Where(l => waitingEpochs.GetValueOrDefault(l.Key) == l.Value &&
                (!sent.TryGetValue(l.Key, out var delivery) || delivery.Epoch != l.Value || !delivery.Delivered)).ToArray();
        }

        if (targets.Length > 0 && Active(seat))
        {
            foreach (var target in targets)
            {
                // 一部だけ届いて送信が失敗しても、終端の Dismiss 対象には残す。
                sent[target.Key] = (target.Value, false);
            }

            await hub.Clients.Clients([.. targets.Select(l => l.Key)]).SendAsync(
                "Incoming",
                new { id = seat.Attempt, department = seat.Label, purpose = seat.Headline, expires = seat.Expires },
                ct);
            foreach (var target in targets)
            {
                // await 後に現在の世代を読み直さない。配送した時点の世代だけを記録する。
                sent[target.Key] = (target.Value, true);
            }
        }

        if (sent.Count == 0)
        {
            notified.Remove(seat.Attempt);
        }
    }

    private async Task Serve(OperatorLease seat, CancellationToken ct)
    {
        Offer? offer;
        lock (gate)
        {
            offer = offers.GetValueOrDefault(seat.Attempt);
            if (offer == null && seat.Manual && relays.TryGetValue(seat.Call, out var start) &&
                generations.GetValueOrDefault(seat.Call) == seat.Media)
            {
                offer = new(seat.Attempt, seat.Department, seat.Expires) { Call = seat.Call, User = seat.User };
                offers.Add(offer.Id, offer);
                if (!start(offer))
                {
                    offers.Remove(offer.Id);
                    offer = null;
                }
            }

            if (offer != null)
            {
                offer.User = seat.User;
            }
        }

        bool stale;
        lock (gate)
        {
            stale = generations.TryGetValue(seat.Call, out var media) && media != seat.Media;
        }

        if (stale && offer != null)
        {
            EndSession(offer);
        }

        if (offer == null || offer.Closed.IsCancellationRequested)
        {
            await Release(seat.Call, seat.Attempt, ct);
            return;
        }

        if (seat.Client == null)
        {
            offer.Bridge?.Cancel();
            return;
        }

        if (seat.Client != instance)
        {
            await Pair(offer, seat, true, ct);
        }

        if (offer.PairedGeneration != seat.Generation || !offer.Ready.Task.IsCompletedSuccessfully || (seat.Client != instance && seat.Heartbeat < Now.AddSeconds(-5)))
        {
            return;
        }

        if (seat.Connected != seat.Generation || seat.Expires <= Now.AddSeconds(8))
        {
            var expires = Now.AddSeconds(12);
            var slot = await records.Update<OperatorSlot>(
                SlotKind,
                Hash(seat.User!),
                old => old?.Attempt == seat.Attempt ? old with { Expires = expires.AddSeconds(12) } : old ?? new(string.Empty, Now),
                ct);
            if (slot.Attempt != seat.Attempt || !(await Departments(seat.User!, ct)).Contains(seat.Department))
            {
                EndSession(offer);
                return;
            }

            await Change(seat, seat with { Connected = seat.Generation, Expires = expires, Heartbeat = seat.Client == instance ? Now : seat.Heartbeat }, ct, notify: false);
        }
    }
}
