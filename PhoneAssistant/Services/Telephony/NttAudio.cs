using System.Net.WebSockets;
using System.Threading.Channels;

namespace PhoneAssistant.Services;

/// <summary>8 kHz の L16 と中継内部の μ-law を 20 ms 単位で変換します。</summary>
/// <param name="socket">通話の照合が済んだ WebSocket。</param>
/// <param name="restored">最初の双方向音声を確認したときの通知。</param>
internal sealed class NttAudio(WebSocket socket, Action? restored = null)
{
    private readonly byte[] packet = new byte[320];
    private int used;
    private int directions;

    /// <summary>音声を中継用の形式に変換します。</summary>
    /// <param name="input">時刻付き音声の出力先。</param>
    /// <param name="ct">処理の中止通知。</param>
    /// <param name="paused">部署呼出中は受信のみ継続し、録音と AI には渡しません。</param>
    /// <returns>切断までのタスク。</returns>
    internal async Task Receive(ChannelWriter<(long At, string Payload)> input, CancellationToken ct, Func<bool>? paused = null)
    {
        var buffer = new byte[4096];
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        long timestamp = 0;
        while (true)
        {
            var count = 0;
            ValueWebSocketReceiveResult result;
            do
            {
                if (count == buffer.Length)
                {
                    throw new InvalidDataException("Oversized NTT message.");
                }

                result = await socket.ReceiveAsync(buffer.AsMemory(count), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                count += result.Count;
            }
            while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Text)
            {
                continue;
            }

            if (count != 320)
            {
                throw new InvalidDataException("Expected 20 ms of L16 audio.");
            }

            if (paused?.Invoke() == true)
            {
                continue;
            }

            // deaf の間に無音フレームすら届かなかった場合も再生位置を実時間に戻します。
            if (elapsed.ElapsedMilliseconds - timestamp > 100)
            {
                timestamp = elapsed.ElapsedMilliseconds / 20 * 20;
            }

            var bytes = new byte[160];
            for (var i = 0; i < bytes.Length; i++)
            {
                var sample = System.Buffers.Binary.BinaryPrimitives.ReadInt16BigEndian(buffer.AsSpan(i * 2));
                AudioCodec.Encode(bytes.AsSpan(i), Codec.Pcmu, sample);
            }

            input.TryWrite((timestamp, Convert.ToBase64String(bytes)));
            Mark(1);
            timestamp += 20;
        }
    }

    /// <summary>音声をフレーム単位で送り、端数は次回に回します。</summary>
    /// <param name="bytes">中継からの μ-law 音声。</param>
    /// <param name="ct">処理の中止通知。</param>
    /// <returns>送信が完了するまでのタスク。</returns>
    internal async Task Send(byte[] bytes, CancellationToken ct)
    {
        foreach (var value in bytes)
        {
            var sample = AudioCodec.Decode([value], Codec.Pcmu);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16BigEndian(packet.AsSpan(used), sample);
            used += 2;
            if (used == packet.Length)
            {
                await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, ct);
                Mark(2);
                used = 0;
            }
        }
    }

    /// <summary>割り込み前の端数を破棄します。</summary>
    internal void Clear() => used = 0;

    private void Mark(int direction)
    {
        if (Interlocked.Or(ref directions, direction) == 3 - direction)
        {
            restored?.Invoke();
        }
    }
}
