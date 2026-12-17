using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace PhoneAssistant.Services;

/// <summary>単一の中継機内で対向する認証済み接続だけを組にします。</summary>
internal sealed class RelayHub
{
    private readonly object gate = new();
    private readonly Dictionary<string, long> nonces = [];
    private readonly Dictionary<string, Pair> rooms = [];
    private readonly ConcurrentDictionary<WebSocket, Channel<byte[]>> subscribers = [];
    private long cleaned;

    /// <summary>署名の有効期間中は同じ接続権の再利用を拒否します。</summary>
    /// <param name="grant">検証済みの短命な署名。</param>
    /// <returns>今回だけに有効なら真。</returns>
    internal bool Consume(RelayProtocol.Grant grant)
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (now > cleaned)
            {
                cleaned = now;
                foreach (var id in nonces.Where(p => p.Value <= now).Select(p => p.Key).ToArray())
                {
                    nonces.Remove(id);
                }

                foreach (var room in rooms.Where(p => p.Value.RetainUntil <= now).Select(p => p.Key).ToArray())
                {
                    rooms.Remove(room);
                }
            }

            return grant.Until > now && nonces.TryAdd(grant.Nonce, grant.Until);
        }
    }

    /// <summary>両端が同じ世代でそろうまで音声を流しません。</summary>
    /// <param name="socket">片側の内部ソケット。</param>
    /// <param name="grant">接続先を限定した権限。</param>
    /// <param name="ct">この要求の中断。</param>
    /// <returns>この組の終了まで待機します。</returns>
    internal async Task Join(WebSocket socket, RelayProtocol.Grant grant, CancellationToken ct)
    {
        Pair pair;
        lock (gate)
        {
            if (!rooms.TryGetValue(grant.Room, out var current) || current.Generation < grant.Generation)
            {
                current?.Stop.Cancel();
                rooms[grant.Room] = current = new Pair(grant.Generation);
            }

            if (current.Generation != grant.Generation || current.Stop.IsCancellationRequested || !current.Peers.TryAdd(grant.Role, socket))
            {
                throw new WebSocketException();
            }

            pair = current;
            if (pair.Peers.Count == 2)
            {
                pair.Stop.CancelAfter(Timeout.InfiniteTimeSpan);
                pair.Paired.TrySetResult();
            }
        }

        using var registration = ct.Register(pair.Stop.Cancel);
        try
        {
            await pair.Paired.Task.WaitAsync(pair.Stop.Token);
            var peer = pair.Peers[grant.Role == RelayProtocol.Phone ? RelayProtocol.Browser : RelayProtocol.Phone];
            await RelayProtocol.Send(socket, new byte[] { RelayProtocol.Ready }, pair.Stop.Token);
            if (pair.BothReady())
            {
                pair.Start.TrySetResult();
            }

            await pair.Start.Task.WaitAsync(pair.Stop.Token);
            await Pipe(socket, peer, grant.Role, pair.Stop.Token);
        }
        finally
        {
            pair.Stop.Cancel();
            lock (gate)
            {
                // 親の世代が進んだ後に到着する古い認証済み要求も期限内は拒否します。
                pair.RetainUntil = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 15;
            }
        }
    }

    /// <summary>制御専用経路上で試行 ID だけを他のアプリへ通知します。遅い相手は定期照合に任せます。</summary>
    /// <param name="socket">認証済みの制御ソケット。</param>
    /// <param name="ct">監視の停止。</param>
    /// <returns>接続が終了するまでの処理。</returns>
    internal async Task Notify(WebSocket socket, CancellationToken ct)
    {
        var queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        subscribers[socket] = queue;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var send = Broadcast();
            var receive = Listen();
            await Task.WhenAny(send, receive);
            await stop.CancelAsync();
            await Task.WhenAll(send, receive);
        }
        finally
        {
            subscribers.TryRemove(socket, out _);
        }

        async Task Broadcast()
        {
            await foreach (var hint in queue.Reader.ReadAllAsync(stop.Token))
            {
                await RelayProtocol.Send(socket, hint, stop.Token);
            }
        }

        async Task Listen()
        {
            var buffer = new byte[32];
            while (true)
            {
                var length = await RelayProtocol.Read(socket, buffer, stop.Token);
                if (!RelayProtocol.ValidHint(Encoding.ASCII.GetString(buffer, 0, length)))
                {
                    throw new WebSocketException();
                }

                var hint = buffer[..length];
                foreach (var target in subscribers)
                {
                    if (target.Key != socket)
                    {
                        target.Value.Writer.TryWrite(hint);
                    }
                }
            }
        }
    }

    private static async Task Pipe(WebSocket source, WebSocket target, byte role, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var losses = 0;
        var queue = Channel.CreateBounded<(byte[] Packet, long Time)>(
            new BoundedChannelOptions(5)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest,
            },
            _ => Drop());

        var send = Write();
        var receive = Read();
        await Task.WhenAny(send, receive);
        await stop.CancelAsync();
        await Task.WhenAll(send, receive);

        void Drop()
        {
            RelayProtocol.Dropped.Add(1, new KeyValuePair<string, object?>("reason", "queue"));
            if (Interlocked.Increment(ref losses) >= 10)
            {
                stop.Cancel();
            }
        }

        async Task Read()
        {
            var buffer = new byte[RelayProtocol.Limit];
            while (true)
            {
                var length = await RelayProtocol.Read(source, buffer, stop.Token);
                var kind = buffer[0];
                var hangup = role == RelayProtocol.Browser && kind == RelayProtocol.End && length == 1;
                if (!hangup && !(kind == RelayProtocol.Audio && length == 169) && !(role == RelayProtocol.Phone && kind == RelayProtocol.Caption && length > 1))
                {
                    throw new WebSocketException();
                }

                queue.Writer.TryWrite((buffer[..length], Stopwatch.GetTimestamp()));
                if (hangup)
                {
                    await Task.Delay(Timeout.Infinite, stop.Token);
                }
            }
        }

        async Task Write()
        {
            await foreach (var (packet, time) in queue.Reader.ReadAllAsync(stop.Token))
            {
                var elapsed = Stopwatch.GetElapsedTime(time).TotalMilliseconds;
                RelayProtocol.QueueTime.Record(elapsed);
                if (elapsed > 100 && packet[0] != RelayProtocol.End)
                {
                    Drop();
                    continue;
                }

                await RelayProtocol.Send(target, packet, stop.Token);
                if (packet[0] == RelayProtocol.End)
                {
                    // 電話側が終話を受けてソケットを閉じるまで逆方向の送信を中断しません。
                    await Task.Delay(Timeout.Infinite, stop.Token);
                }

                Interlocked.Exchange(ref losses, 0);
            }
        }
    }

    private sealed class Pair(long generation)
    {
        private int ready;

        public CancellationTokenSource Stop { get; } = new(TimeSpan.FromSeconds(5));

        public Dictionary<byte, WebSocket> Peers { get; } = [];

        public TaskCompletionSource Paired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Start { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Generation { get; } = generation;

        public long RetainUntil { get; set; } = long.MaxValue;

        public bool BothReady() => Interlocked.Increment(ref ready) == 2;
    }
}
