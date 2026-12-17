using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace PhoneAssistant.Services;

/// <summary>音声中継専用の接続権とフレームを定義します。通話識別子や相手番号をネットワークに出しません。</summary>
internal static class RelayProtocol
{
    /// <summary>電話側からの接続権。</summary>
    internal const byte Phone = 1;

    /// <summary>ブラウザー側からの接続権。</summary>
    internal const byte Browser = 2;

    /// <summary>再照合を促す通知だけを扱う接続権。</summary>
    internal const byte Control = 3;

    /// <summary>双方の認証が成立したときに一度だけ返すメッセージ。</summary>
    internal const byte Ready = 4;

    /// <summary>音声の種別。続く8バイトは連番、残りは20ms分の PCMU。</summary>
    internal const byte Audio = 5;

    /// <summary>電話側から担当者への字幕。</summary>
    internal const byte Caption = 6;

    /// <summary>担当者による明示的な終話。</summary>
    internal const byte End = 7;

    /// <summary>字幕を含む単一メッセージの最大長。</summary>
    internal const int Limit = 16384;

    private const int BodySize = 70;
    private static readonly Meter Meter = new("PhoneAssistant.OperatorRelay");

    /// <summary>Gets the send histogram. 送信時間を集計します。</summary>
    internal static Histogram<double> SendTime { get; } = Meter.CreateHistogram<double>("relay.send", "ms");

    /// <summary>Gets the queue histogram. キュー内の滞留時間を集計します。</summary>
    internal static Histogram<double> QueueTime { get; } = Meter.CreateHistogram<double>("relay.queue", "ms");

    /// <summary>Gets the loss counter. 古くなった音声の廃棄と、受信連番の欠落を数えます。</summary>
    internal static Counter<long> Dropped { get; } = Meter.CreateCounter<long>("relay.dropped");

    /// <summary>接続権の鍵が弱い場合は中継を開始しません。</summary>
    /// <param name="value">設定から読み込んだ Base64 値。</param>
    /// <returns>署名用の鍵。</returns>
    internal static byte[] Key(string value)
    {
        var key = Convert.FromBase64String(value);
        return key.Length >= 32 ? key : throw new InvalidOperationException("OperatorRelayKey が短すぎます。");
    }

    /// <summary>ノード、通話、試行、世代と方向を固定した一度限りの署名を作ります。</summary>
    /// <param name="key">内部接続の署名鍵。</param>
    /// <param name="node">中継先の固定番号。</param>
    /// <param name="call">着信 ID。</param>
    /// <param name="attempt">転送試行 ID。</param>
    /// <param name="generation">再接続のたびに増やす世代。</param>
    /// <param name="role">電話、ブラウザー、または制御。</param>
    /// <returns>Authorization に格納する短命の値。</returns>
    internal static string Issue(byte[] key, int node, string call, string attempt, long generation, byte role)
    {
        Span<byte> token = stackalloc byte[BodySize + 32];
        token[0] = 1;
        token[1] = role;
        BinaryPrimitives.WriteInt32BigEndian(token[2..], node);
        BinaryPrimitives.WriteInt64BigEndian(token[6..], generation);
        BinaryPrimitives.WriteInt64BigEndian(token[14..], DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 10);
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"room\0{call}\0{attempt}"), token[22..54]);
        RandomNumberGenerator.Fill(token[54..BodySize]);
        HMACSHA256.HashData(key, token[..BodySize], token[BodySize..]);
        return "Bearer " + Convert.ToBase64String(token);
    }

    /// <summary>署名、有効期間、ノード、接続先の種別を検証します。再使用は中継機でも拒否します。</summary>
    /// <param name="key">署名用の鍵。</param>
    /// <param name="node">受信した中継機の番号。</param>
    /// <param name="header">受信した認証ヘッダー。</param>
    /// <param name="control">制御通知用エンドポイントの場合に真。</param>
    /// <returns>正しい接続権。無効なら空。</returns>
    internal static Grant? Verify(byte[] key, int node, string header, bool control)
    {
        Span<byte> token = stackalloc byte[BodySize + 32];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) ||
            !Convert.TryFromBase64String(header[7..], token, out var length) || length != token.Length ||
            !CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, token[..BodySize]), token[BodySize..]) ||
            token[0] != 1 || BinaryPrimitives.ReadInt32BigEndian(token[2..]) != node ||
            (control ? token[1] != Control : token[1] is not (Phone or Browser)))
        {
            return null;
        }

        var generation = BinaryPrimitives.ReadInt64BigEndian(token[6..]);
        var until = BinaryPrimitives.ReadInt64BigEndian(token[14..]);
        return generation < 0 || until <= now || until > now + 12 ? null :
            new(Convert.ToHexString(token[22..54]), token[1], generation, until, Convert.ToHexString(token[54..BodySize]));
    }

    /// <summary>再照合の通知に限って中継し、任意の本文の配信を防ぎます。</summary>
    /// <param name="hint">固定の通知または試行 ID。</param>
    /// <returns>受け付ける通知なら真。</returns>
    internal static bool ValidHint(string hint) => hint == "desk" || (hint.Length == 32 && Guid.TryParseExact(hint, "N", out _));

    /// <summary>断片化したバイナリを上限まで読み、不正なフレームでは接続を中止します。</summary>
    /// <param name="socket">受信元。</param>
    /// <param name="buffer">一度に受理できる長さ。</param>
    /// <param name="ct">切断通知。</param>
    /// <returns>メッセージの長さ。</returns>
    internal static async Task<int> Read(WebSocket socket, Memory<byte> buffer, CancellationToken ct)
    {
        var length = 0;
        while (length < buffer.Length)
        {
            var frame = await socket.ReceiveAsync(buffer[length..], ct);
            if (frame.MessageType != WebSocketMessageType.Binary || frame.Count == 0)
            {
                throw new WebSocketException();
            }

            length += frame.Count;
            if (frame.EndOfMessage)
            {
                return length;
            }
        }

        throw new WebSocketException();
    }

    /// <summary>一方向の単一送信処理からだけ呼び、送信の停滞は切断として扱います。</summary>
    /// <param name="socket">送信先。</param>
    /// <param name="frame">送信するバイナリ。</param>
    /// <param name="ct">切断通知。</param>
    /// <returns>送信完了を待つタスク。</returns>
    internal static async Task Send(WebSocket socket, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(300);
        var start = Stopwatch.GetTimestamp();
        await socket.SendAsync(frame, WebSocketMessageType.Binary, true, budget.Token);
        SendTime.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    /// <summary>認証済みの接続を同じ転送試行の別方向だけに結び付ける情報。</summary>
    /// <param name="Room">試行と着信をまとめた認証コード。</param>
    /// <param name="Role">許可された方向。</param>
    /// <param name="Generation">現在の接続世代。</param>
    /// <param name="Until">再使用を拒否する期限。</param>
    /// <param name="Nonce">一度しか受け付けない乱数。</param>
    internal sealed record Grant(string Room, byte Role, long Generation, long Until, string Nonce);
}
