using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>制御専用ソケットで再読込の契機だけを伝えます。欠落や重複は定期照合で回収します。</summary>
/// <param name="options">接続先と共通の署名鍵。</param>
/// <param name="log">秘密値を含まない接続状態の記録。</param>
public sealed class OperatorSignals(PhoneOptions options, ILogger<OperatorSignals> log) : BackgroundService
{
    private readonly Channel<string> queue = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });

    /// <summary>通知を受けた処理が改めて保存済み状態を確認するための合図。</summary>
    internal event Action<string>? Wake;

    /// <inheritdoc/>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.DistributedReceptionEnabled)
        {
            RelayConnection.Validate(options);
        }

        return base.StartAsync(cancellationToken);
    }

    /// <summary>音声処理を止めずに通知を予約します。</summary>
    /// <param name="id">転送の識別子または待機状態を照合する固定値。</param>
    internal void Publish(string id)
    {
        if (options.OperatorRelayUrls.Length > 0 && RelayProtocol.ValidHint(id))
        {
            queue.Writer.TryWrite(id);
        }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if ((!options.DistributedReceptionEnabled && !options.TransferSignalsEnabled) || options.OperatorRelayUrls.Length == 0)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var socket = await RelayConnection.Open(options, 0, string.Empty, string.Empty, 0, RelayProtocol.Control, stoppingToken);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var send = Send(socket, linked.Token);
                var receive = Receive(socket, linked.Token);
                await Task.WhenAny(send, receive);
                await linked.CancelAsync();
                await Task.WhenAll(send, receive);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Relay notifications unavailable {Error}", error.GetType().Name);
            }

            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }

    private async Task Send(WebSocket socket, CancellationToken ct)
    {
        await foreach (var hint in queue.Reader.ReadAllAsync(ct))
        {
            await RelayProtocol.Send(socket, Encoding.ASCII.GetBytes(hint), ct);
        }
    }

    private async Task Receive(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[32];
        while (true)
        {
            var length = await RelayProtocol.Read(socket, buffer, ct);
            var hint = Encoding.ASCII.GetString(buffer, 0, length);
            if (RelayProtocol.ValidHint(hint))
            {
                Wake?.Invoke(hint);
            }
        }
    }
}
