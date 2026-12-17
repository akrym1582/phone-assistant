using System.Net.WebSockets;
using System.Text.Json;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>
/// WebSocket の途中で分割された受信データを一つの JSON イベントに戻し、複数の処理からの送信を順番に流します。
/// </summary>
/// <param name="socket">このラッパーが所有し、破棄時に閉じる WebSocket。</param>
public sealed class JsonSocket(WebSocket socket) : IDisposable
{
    private readonly SemaphoreSlim sends = new(1);

    /// <summary>Gets or sets the initial event. 公開済みエージェントへの追加指示は開始通知の後に一度だけ送ります。</summary>
    internal object? OnStart { get; set; }

    /// <summary>
    /// 音声や制御イベントを一つのテキストメッセージとして送ります。複数の送信を同時に開始しても、メッセージが混ざらないよう順番を守ります。
    /// </summary>
    /// <param name="value">接続先の仕様に沿った JSON 化可能なイベント。</param>
    /// <param name="ct">送信順の待機または送信を中止するためのトークン。</param>
    /// <returns>送信が終わるまでのタスク。</returns>
    public async Task Send(object value, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, DataJson.Options);
        await sends.WaitAsync(ct);
        try
        {
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            sends.Release();
        }
    }

    /// <summary>
    /// 次の JSON イベントを最後まで読み取ります。読み取り側はソケットごとに一つにしてください。
    /// </summary>
    /// <param name="ct">次のイベントを待つ処理を中止するためのトークン。</param>
    /// <returns>受信した JSON。相手が接続を閉じた場合は空です。</returns>
    /// <exception cref="InvalidDataException">テキスト以外のメッセージ、または上限を超えたメッセージが届いた場合。</exception>
    public async Task<JsonElement?> Receive(CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            if (result.MessageType != WebSocketMessageType.Text || output.Length + result.Count > 1_048_576)
            {
                throw new InvalidDataException("Invalid WebSocket JSON message.");
            }

            output.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        output.Position = 0;
        using var json = await JsonDocument.ParseAsync(output, cancellationToken: ct);
        if (OnStart is { } command && json.RootElement.Text("type") == "session.started")
        {
            OnStart = null;
            await Send(command, ct);
        }

        return json.RootElement.Clone();
    }

    /// <summary>
    /// 正常な終了を待てないときに接続を中断し、受信を待っている処理も先へ進めます。
    /// </summary>
    public void Abort() => socket.Abort();

    /// <summary>
    /// 所有する接続と送信順を制御する資源を解放します。必要な終了メッセージは事前に送ってください。
    /// </summary>
    public void Dispose()
    {
        socket.Dispose();
        sends.Dispose();
    }
}
