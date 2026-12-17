using System.Buffers.Binary;
using System.Net.WebSockets;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>電話と受電ブラウザーの担当プロセスが異なるときだけ専用中継に参加します。</summary>
/// <param name="options">個別に到達できる中継機と認証設定。</param>
/// <param name="log">識別子や音声を含めない状態記録。</param>
public sealed class OperatorRelay(PhoneOptions options, ILogger<OperatorRelay> log)
{
    /// <summary>双方の認証後に音声を切り替えます。通信障害は呼び出し元に通知し、明示的な終話と区別します。</summary>
    /// <param name="offer">この担当者だけに渡す音声キュー。</param>
    /// <param name="call">元の着信。</param>
    /// <param name="generation">共有ストアで確定した接続世代。</param>
    /// <param name="node">共有ストアで確定した中継先。</param>
    /// <param name="phoneSide">電話側の接続なら真。</param>
    /// <param name="ct">所有期限や権限の失効通知。</param>
    /// <returns>終話までの中継処理。</returns>
    internal async Task Run(OperatorDesk.Offer offer, string call, long generation, int node, bool phoneSide, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, offer.Closed.Token);
        var role = phoneSide ? RelayProtocol.Phone : RelayProtocol.Browser;
        using var socket = await RelayConnection.Open(options, node, call, offer.Id, generation, role, linked.Token);
        var buffer = new byte[RelayProtocol.Limit];
        using (var pairing = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
        {
            pairing.CancelAfter(TimeSpan.FromSeconds(6));
            if (await RelayProtocol.Read(socket, buffer, pairing.Token) != 1 || buffer[0] != RelayProtocol.Ready)
            {
                throw new WebSocketException();
            }
        }

        linked.Token.ThrowIfCancellationRequested();
        if (offer.Ready.Task.IsCompletedSuccessfully)
        {
            // 別ノードとの再合流中に残った旧世代の音声を再生しません。
            var pending = (phoneSide ? offer.Caller : offer.Microphone).Reader;
            while (pending.TryRead(out _))
            {
                RelayProtocol.Dropped.Add(1, new KeyValuePair<string, object?>("reason", "reconnect"));
            }
        }

        log.LogDebug("Relay paired on node {Node} side {Side}", node, role);
        offer.PairedGeneration = generation;
        offer.Ready.TrySetResult();
        var receive = Receive(socket, offer, phoneSide, buffer, linked.Token);
        var send = Send(socket, offer, phoneSide, linked.Token);
        var first = await Task.WhenAny(send, receive);
        if (!phoneSide && first == send && send.IsCompletedSuccessfully)
        {
            // 送信直後に接続をリセットせず、終話を受けた電話側からの切断を待ちます。
            await Task.WhenAny(receive, Task.Delay(500, ct));
        }

        await linked.CancelAsync();
        try
        {
            await Task.WhenAll(send, receive);
        }
        catch (Exception) when (first.IsCompletedSuccessfully)
        {
            // 明示的な終話が先に完了したため、逆向きの送受信も停止しました。
        }
    }

    private static async Task Receive(WebSocket socket, OperatorDesk.Offer offer, bool phoneSide, byte[] buffer, CancellationToken ct)
    {
        var target = phoneSide ? offer.Microphone : offer.Caller;
        long next = 0;
        while (true)
        {
            var length = await RelayProtocol.Read(socket, buffer, ct);
            ct.ThrowIfCancellationRequested();
            if (phoneSide && length == 1 && buffer[0] == RelayProtocol.End)
            {
                offer.End.TrySetResult("completed");
                return;
            }

            if (!phoneSide && length > 1 && buffer[0] == RelayProtocol.Caption)
            {
                offer.Captions.Writer.TryWrite(buffer[1..length]);
                continue;
            }

            if (length != 169 || buffer[0] != RelayProtocol.Audio)
            {
                throw new WebSocketException();
            }

            var number = BinaryPrimitives.ReadInt64BigEndian(buffer.AsSpan(1));
            if (number < next)
            {
                throw new WebSocketException();
            }

            if (number > next)
            {
                RelayProtocol.Dropped.Add(number - next, new KeyValuePair<string, object?>("reason", "sequence"));
            }

            next = number + 1;
            target.Writer.TryWrite(buffer[9..length]);
        }
    }

    private static async Task Send(WebSocket socket, OperatorDesk.Offer offer, bool phoneSide, CancellationToken ct)
    {
        var source = (phoneSide ? offer.Caller : offer.Microphone).Reader;
        var packet = new byte[169];
        packet[0] = RelayProtocol.Audio;
        long sequence = 0;
        Task<bool>? audio = null;
        Task<bool>? caption = null;
        while (!ct.IsCancellationRequested)
        {
            audio ??= source.WaitToReadAsync(ct).AsTask();
            if (phoneSide)
            {
                caption ??= offer.Captions.Reader.WaitToReadAsync(ct).AsTask();
                await Task.WhenAny(audio, caption);
            }
            else if (await Task.WhenAny(audio, offer.End.Task) == offer.End.Task || offer.End.Task.IsCompleted)
            {
                if (await offer.End.Task != "completed")
                {
                    throw new WebSocketException();
                }

                await RelayProtocol.Send(socket, new byte[] { RelayProtocol.End }, ct);
                return;
            }

            if (audio.IsCompleted)
            {
                if (!await audio)
                {
                    throw new WebSocketException();
                }

                audio = null;
                if (source.TryRead(out var data))
                {
                    if (data.Length != 160)
                    {
                        throw new InvalidDataException();
                    }

                    BinaryPrimitives.WriteInt64BigEndian(packet.AsSpan(1), sequence++);
                    data.CopyTo(packet, 9);
                    await RelayProtocol.Send(socket, packet, ct);
                }
            }

            if (caption?.IsCompleted == true)
            {
                if (!await caption)
                {
                    throw new WebSocketException();
                }

                caption = null;
                if (offer.Captions.Reader.TryRead(out var text) && text.Length is > 0 and < RelayProtocol.Limit)
                {
                    var frame = new byte[text.Length + 1];
                    frame[0] = RelayProtocol.Caption;
                    text.CopyTo(frame, 1);
                    await RelayProtocol.Send(socket, frame, ct);
                }
            }
        }

        ct.ThrowIfCancellationRequested();
    }
}
