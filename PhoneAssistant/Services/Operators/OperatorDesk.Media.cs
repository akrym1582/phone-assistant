using System.Security.Cryptography;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>認証したブラウザーと電話の両端を、同じ世代の中継先にだけ接続します。</summary>
public sealed partial class OperatorDesk
{
    /// <summary>ブラウザーの明示的な終話と接続障害を区別します。</summary>
    /// <param name="offer">認証済みの音声接続。</param>
    /// <returns>以前のチケットを無効化するまでの処理。</returns>
    internal async Task BrowserClosed(Offer offer)
    {
        if (!options.DistributedReceptionEnabled || offer.Call == null)
        {
            offer.End.TrySetResult("operator-disconnected");
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (offer.End.Task.IsCompletedSuccessfully && await offer.End.Task == "completed")
            {
                if (offer.Pump != null)
                {
                    await offer.Pump.WaitAsync(timeout.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }

                return;
            }

            var current = await records.Read<OperatorLease>(LeaseKind, offer.Call, timeout.Token);
            if (current != null && current.Attempt == offer.Id && current.User == offer.User && current.Client == instance &&
                current.Generation == offer.Generation && Active(current))
            {
                var waiting = Next(current) with
                {
                    Client = null,
                    Heartbeat = null,
                    Connected = Math.Max(current.Connected, offer.PairedGeneration),
                    Expires = Now.AddSeconds(10),
                };
                await Change(current, waiting, timeout.Token);
            }
        }
        catch (Exception error)
        {
            log.LogWarning("Operator connection will expire {Error}", error.GetType().Name);
        }
        finally
        {
            lock (gate)
            {
                if (browsers.GetValueOrDefault(offer.Id) == offer)
                {
                    browsers.Remove(offer.Id);
                    offer.Closed.Cancel();
                }
            }
        }
    }

    private async Task<Offer?> ConnectShared(string id, string ticket, string user, string[] departments, CancellationToken ct)
    {
        if (await Find(id, ct) is not { Hash: { } hash, Client: null } seat || seat.User != user ||
            !departments.Contains(seat.Department) || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash), Convert.FromHexString(Hash(ticket))))
        {
            return null;
        }

        var connecting = seat with { Hash = null, Client = instance, Heartbeat = Now };
        if (!await Change(seat, connecting, ct))
        {
            return null;
        }

        if (seat.Owner == instance)
        {
            while (Now < seat.Expires)
            {
                lock (gate)
                {
                    if (offers.TryGetValue(id, out var phone) && !phone.Closed.IsCancellationRequested)
                    {
                        phone.Arm(seat.Expires);
                        phone.User = user;
                        phone.Bridge?.Cancel();
                        phone.Generation = seat.Generation;
                        phone.PairedGeneration = seat.Generation;
                        return phone;
                    }
                }

                await Task.Delay(25, ct);
            }

            return null;
        }

        var browser = new Offer(id, seat.Department, seat.Expires) { User = user, Call = seat.Call };
        browser.Arm(seat.Expires);
        lock (gate)
        {
            if (browsers.TryGetValue(id, out var previous))
            {
                EndSession(previous);
            }

            browsers[id] = browser;
        }

        wake.Writer.TryWrite(false);
        try
        {
            await browser.Ready.Task.WaitAsync(ct);
            return browser;
        }
        catch
        {
            await BrowserClosed(browser);
            throw;
        }
    }

    private async Task Pair(Offer offer, OperatorLease seat, bool phoneSide, CancellationToken ct)
    {
        if (offer.Generation == seat.Generation)
        {
            return;
        }

        if (offer.Generation > seat.Generation || offer.End.Task.IsCompleted || seat.Client == null)
        {
            return;
        }

        if (offer.Bridge != null)
        {
            await offer.Bridge.CancelAsync();
            if (offer.Pump != null)
            {
                await offer.Pump.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                ct.ThrowIfCancellationRequested();
            }
        }

        if (!Active(seat) || offer.Closed.IsCancellationRequested)
        {
            return;
        }

        offer.Generation = seat.Generation;
        offer.Bridge = CancellationTokenSource.CreateLinkedTokenSource(offer.Closed.Token);
        offer.Pump = Pump(offer, seat, phoneSide, offer.Bridge.Token);
    }

    private async Task Pump(Offer offer, OperatorLease seat, bool phoneSide, CancellationToken ct)
    {
        try
        {
            await relay!.Run(offer, seat.Call, seat.Generation, seat.Node, phoneSide, ct);
        }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested || offer.End.Task.IsCompleted)
            {
                return;
            }

            log.LogWarning("Operator relay interrupted {Error}", error.GetType().Name);
            if (!phoneSide)
            {
                return;
            }

            try
            {
                await Task.Delay(300, ct);
                var latest = await records.Read<OperatorLease>(LeaseKind, seat.Call, ct);
                if (latest != null && latest.Attempt == seat.Attempt && latest.Generation == seat.Generation && latest.Client != null && Active(latest))
                {
                    if (latest.Generation - latest.Connected >= Math.Max(2, options.OperatorRelayUrls.Length))
                    {
                        EndSession(offer);
                        return;
                    }

                    await Change(latest, Next(latest), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 新世代に切り替え済みなので旧世代からの通知は破棄します。
            }
            catch (Exception failure)
            {
                log.LogWarning("Operator relay retry failed {Error}", failure.GetType().Name);
                EndSession(offer);
            }
        }
    }
}
