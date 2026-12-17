using System.Net.WebSockets;

namespace PhoneAssistant.Services;

/// <summary>担当者との音声接続を認証し、WebSocket で 20 ミリ秒のフレームを受け渡します。</summary>
internal static class OperatorMedia
{
    /// <summary>待機通知と音声の経路を、既存のサインインで利用できるようにします。</summary>
    /// <param name="app">既存の管理画面と同じオリジンで経路を公開するアプリ。</param>
    internal static void Map(WebApplication app)
    {
        app.MapHub<OperatorHub>("/operator/hub");
        app.MapPost("/operator/reconnect/{id}", Reconnect).RequireAuthorization("View").ExcludeFromDescription();
        app.MapGet("/operator/audio/{id}", Connect).RequireAuthorization("View").ExcludeFromDescription();
    }

    /// <summary>別サイトがサインイン中のブラウザーを使って受話することを防ぎます。</summary>
    /// <param name="request">ブラウザーの Origin と要求先を持つリクエスト。</param>
    /// <returns>要求が同じホストとポートから発行された場合は真。</returns>
    internal static bool ValidOrigin(HttpRequest request) =>
        Uri.TryCreate(request.Headers.Origin, UriKind.Absolute, out var origin) &&
        origin.Authority.Equals(request.Host.Value, StringComparison.OrdinalIgnoreCase);

    private static async Task<IResult> Reconnect(string id, HttpContext context, OperatorDesk desk)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Request.Headers["X-Phone-Admin"] != "1" || OperatorDesk.Identity(context.User) is not { } user)
        {
            return Results.Forbid();
        }

        var ticket = await desk.Reconnect(id, user, context.RequestAborted);
        return ticket == null ? Results.Conflict() : Results.Ok(new { ticket });
    }

    private static async Task Connect(string id, HttpContext context, OperatorDesk desk)
    {
        var ct = context.RequestAborted;
        var user = OperatorDesk.Identity(context.User);
        if (user is null || !context.WebSockets.IsWebSocketRequest || !ValidOrigin(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var auth = CancellationTokenSource.CreateLinkedTokenSource(ct);
        auth.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[321];
        OperatorDesk.Offer? offer = null;
        try
        {
            var request = await socket.ReceiveAsync(buffer.AsMemory(), auth.Token);
            if (request is not { MessageType: WebSocketMessageType.Text, EndOfMessage: true, Count: 64 } ||
                (offer = await desk.Connect(id, System.Text.Encoding.ASCII.GetString(buffer, 0, 64), user, auth.Token)) is null)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "invalid ticket", auth.Token);
                return;
            }

            TransferMetrics.Mark("web.auth", "browser", "web");
            var first = true;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, offer.Closed.Token);
            var send = Send(socket, offer, linked.Token);
            offer.Ready.TrySetResult();
            try
            {
                while (!send.IsCompleted)
                {
                    var result = await socket.ReceiveAsync(buffer.AsMemory(), linked.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }

                    if (result is { MessageType: WebSocketMessageType.Text, EndOfMessage: true, Count: 3 } &&
                        buffer.AsSpan(0, 3).SequenceEqual("end"u8))
                    {
                        offer.End.TrySetResult("completed");
                        break;
                    }

                    if (result is not { MessageType: WebSocketMessageType.Binary, EndOfMessage: true, Count: 320 })
                    {
                        break;
                    }

                    var frame = new byte[160];
                    for (var i = 0; i < frame.Length; i++)
                    {
                        AudioCodec.Encode(frame.AsSpan(i, 1), Codec.Pcmu, AudioCodec.Decode(buffer.AsSpan(i * 2, 2), Codec.Pcm16));
                    }

                    if (first)
                    {
                        TransferMetrics.Mark("web.operator.audio", "browser", "web");
                        first = false;
                    }

                    offer.Microphone.Writer.TryWrite(frame);
                }
            }
            finally
            {
                await linked.CancelAsync();
                await send;
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException)
        {
            // ブラウザー終了と通信障害は転送側に同じ切断結果として渡します。
        }
        finally
        {
            if (offer != null)
            {
                await desk.BrowserClosed(offer);
            }
        }
    }

    private static async Task Send(WebSocket socket, OperatorDesk.Offer offer, CancellationToken ct)
    {
        var first = true;
        await foreach (var source in offer.Caller.Reader.ReadAllAsync(ct))
        {
            var pcm = new byte[320];
            for (var i = 0; i < source.Length; i++)
            {
                AudioCodec.Encode(pcm.AsSpan(i * 2, 2), Codec.Pcm16, AudioCodec.Decode(source.AsSpan(i, 1), Codec.Pcmu));
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(300));
            try
            {
                await socket.SendAsync(pcm.AsMemory(), WebSocketMessageType.Binary, true, deadline.Token);
                if (first)
                {
                    TransferMetrics.Mark("web.caller.audio", "browser", "web");
                    first = false;
                }

                if (offer.Captions.Reader.TryRead(out var caption))
                {
                    await socket.SendAsync(caption.AsMemory(), WebSocketMessageType.Text, true, deadline.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                socket.Abort();
                return;
            }
        }
    }
}
