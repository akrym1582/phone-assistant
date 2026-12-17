using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using PhoneAssistant.Services;

namespace PhoneAssistant.Controllers;

/// <summary>認証した着信イベントの進行に合わせて Calls API を呼びます。</summary>
/// <param name="ntt">通知と音声接続を検証する窓口。</param>
/// <param name="settings">着信時の公開版。</param>
/// <param name="calls">再送の判定にも使う履歴。</param>
/// <param name="recordings">保存期限を登録するサービス。</param>
/// <param name="relay">認証後の音声中継。</param>
/// <param name="transfers">子通話の通知を永続化する窓口。</param>
/// <param name="recovery">音声試行の保存と切断の検出。</param>
[Route("ntt")]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class NttCpaasController(NttCpaas ntt, SettingsService settings, Calls calls,
    RecordingWriter recordings, CallRelay relay, NttTransfers transfers, NttRecovery recovery) : ControllerBase
{
    /// <summary>着信に応答し、案内が完了した通話だけを AI へ接続します。</summary>
    /// <param name="notification">Calls API のイベント。</param>
    /// <param name="ct">通知の処理期限。</param>
    /// <returns>処理済みの通知にも成功を返します。</returns>
    [HttpPost("events")]
    public async Task<IActionResult> Events([FromBody] JsonElement notification, CancellationToken ct)
    {
        if (!ntt.Authorized(Request.Headers.Authorization.ToString()))
        {
            return Unauthorized();
        }

        var id = "NT" + notification.Text("callId");
        if (!NttCpaas.IsHistoryId(id))
        {
            return BadRequest();
        }

        var type = notification.Text("type");
        var properties = notification.TryGetProperty("properties", out var data) ? data : default;
        if (type == "CALL_RECEIVED")
        {
            if (properties.ValueKind != JsonValueKind.Object || !properties.TryGetProperty("call", out var incoming) ||
                incoming.Text("id") != id[2..] || !ntt.Accepts(incoming.Text("to")))
            {
                return Unauthorized();
            }

            var publication = await settings.Current(ct);
            var forwardedFrom = NttCpaas.ForwardedFrom(properties, publication.Settings.People);
            var call = await calls.Start(id, incoming.Text("from"), publication, ct, forwardedFrom);
            await recordings.Register(call, ct);
        }

        var current = await calls.Get(id, ct);
        if (current is null && type is "CALL_ESTABLISHED" or "CALL_FAILED" or "CALL_FINISHED")
        {
            await transfers.Notify(id[2..], type, properties, ct);
            if (type != "CALL_ESTABLISHED")
            {
                await recovery.ChildEnded(id[2..], ct);
            }

            return Ok();
        }

        if (current is null || current.Ended is not null)
        {
            return Ok();
        }

        if (type is "CALL_FINISHED" or "CALL_FAILED")
        {
            await Finish(type == "CALL_FAILED" ? "failed" : "completed");
            if (current.Ntt != null)
            {
                await recovery.Lost(id, current.Ntt.Generation, ct);
            }

            return Ok();
        }

        try
        {
            if (type == "CALL_RECEIVED" && await Advance("starting", "ntt_answering"))
            {
                var pinned = await settings.Get(current.PublicationId, ct);
                if (Reception.Blocked(pinned.Settings, current.From))
                {
                    await calls.Update(id, Reception.Reject, ct);
                    await ntt.Send(id, "hangup", new { }, ct);
                    return Ok();
                }

                await ntt.Send(id, "answer", new { }, ct);
            }
            else if (type == "CALL_ESTABLISHED" && await Advance("ntt_answering", "ntt_notice"))
            {
                var pinned = await settings.Get(current.PublicationId, ct);
                var text = Reception.Closed(pinned, current.Started)?.Message ??
                    (pinned.Settings.Record ? pinned.Settings.Notice : "AIが応答します。");
                await ntt.Send(id, "say", new { text, language = "ja" }, ct);
            }
            else if (type == "SAY_FINISHED" && await Advance("ntt_notice", "ntt_connecting"))
            {
                var pinned = await settings.Get(current.PublicationId, ct);
                var played = properties.ValueKind == JsonValueKind.Object &&
                    properties.TryGetProperty("playedCompletely", out var result) && result.ValueKind == JsonValueKind.True;
                var closed = Reception.Closed(pinned, current.Started);
                if (!played || closed.HasValue)
                {
                    await Finish(played ? closed!.Value.Status : "failed");
                    await ntt.Send(id, "hangup", new { }, ct);
                }
                else
                {
                    await recovery.Start(current, ct);
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException or KeyNotFoundException && !ct.IsCancellationRequested)
        {
            await Finish("failed");
            await ntt.Send(id, "hangup", new { }, ct);
            return StatusCode(502);
        }

        return Ok();

        async Task<bool> Advance(string expected, string next)
        {
            var changed = false;
            await calls.Update(
                id,
                old =>
                {
                    changed = old.Ended is null && old.Status == expected;
                    return changed ? old with { Status = next } : old;
                },
                ct);
            return changed;
        }

        Task Finish(string status) => calls.Update(
            id,
            old => old.Ended is not null ? old : old with
            {
                Ended = DateTimeOffset.UtcNow,
                Status = old.Transfers.LastOrDefault() is { Ntt: not null, Answered: not null } ? "transferred" : status,
                RecordingReady = old.Segments.Length == 0,
            },
            ct);
    }

    /// <summary>接続直後のメッセージで照合するため、有効な契約だけ WebSocket に昇格します。</summary>
    /// <param name="ct">接続が切れたときに中継を停止するトークン。</param>
    /// <returns>接続終了までのタスク。</returns>
    [HttpGet("media")]
    public async Task Media(CancellationToken ct)
    {
        if (!ntt.Enabled || !HttpContext.WebSockets.IsWebSocketRequest)
        {
            Response.StatusCode = 400;
            return;
        }

        using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
        await relay.Run(socket, ct, ntt);
    }
}
