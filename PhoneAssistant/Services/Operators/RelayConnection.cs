using System.Net.WebSockets;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>内部中継への音声接続と通知接続で同じノード選択・認証を使います。</summary>
internal static class RelayConnection
{
    /// <summary>転送権を URL に含めず、個別指定した中継機だけに接続します。</summary>
    /// <param name="options">全インスタンスが共有する設定。</param>
    /// <param name="node">永続化された中継先の番号。</param>
    /// <param name="call">着信識別子。通知経路では空。</param>
    /// <param name="attempt">転送試行。通知経路では空。</param>
    /// <param name="generation">音声の再接続世代。</param>
    /// <param name="role">接続の用途と方向。</param>
    /// <param name="ct">接続の中止通知。</param>
    /// <returns>接続したソケット。呼び出し側で破棄します。</returns>
    internal static async Task<ClientWebSocket> Open(PhoneOptions options, int node, string call, string attempt, long generation, byte role, CancellationToken ct)
    {
        var uri = Endpoint(options, node);
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(2);
            socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(2);
            socket.Options.SetRequestHeader("Authorization", RelayProtocol.Issue(RelayProtocol.Key(options.OperatorRelayKey), node, call, attempt, generation, role));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await socket.ConnectAsync(role == RelayProtocol.Control ? new Uri(uri, "/control") : uri, timeout.Token);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>誤った中継先の指定を受電開始前に検出します。</summary>
    /// <param name="options">全台が共有するノードの設定。</param>
    internal static void Validate(PhoneOptions options)
    {
        _ = RelayProtocol.Key(options.OperatorRelayKey);
        var urls = options.OperatorRelayUrls;
        if (urls.Length == 0 || Enumerable.Range(0, urls.Length).Select(i => Endpoint(options, i)).Distinct().Count() != urls.Length)
        {
            throw new InvalidOperationException("OperatorRelayUrls に中継先を重複なく指定してください。");
        }
    }

    private static Uri Endpoint(PhoneOptions options, int node)
    {
        if ((uint)node >= options.OperatorRelayUrls.Length ||
            !Uri.TryCreate(options.OperatorRelayUrls[node], UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.PathAndQuery != "/relay" ||
            uri.Scheme != "wss")
        {
            throw new InvalidOperationException("OperatorRelayUrls に内部の wss:// ホストと /relay を設定してください。");
        }

        return uri;
    }
}
