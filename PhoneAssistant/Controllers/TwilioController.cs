using Microsoft.AspNetCore.Mvc;
using PhoneAssistant.Services;
using Twilio.TwiML;
using Say = Twilio.TwiML.Voice.Say;

namespace PhoneAssistant.Controllers;

/// <summary>
/// Twilio からの着信、メディア接続、転送結果を受け付けます。各入口で通知を確認し、途中で接続を切り替えても一つの着信履歴に結びつけます。
/// </summary>
/// <param name="telephony">署名の検証と TwiML の作成を行う Twilio 窓口。</param>
/// <param name="settings">着信時の公開版を取得するサービス。</param>
/// <param name="calls">着信と転送を記録する通話履歴。</param>
/// <param name="recordings">着信ごとに音声の保存期限を登録するサービス。</param>
/// <param name="relay">署名を確認した音声接続を AzureLive へつなぐ中継。</param>
/// <param name="tools">署名付きの転送結果を履歴に反映するサービス。</param>
/// <param name="recovery">同一通話への接続発行と復旧通知の照合。</param>
[Route("twilio")]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class TwilioController(Telephony telephony, SettingsService settings, Calls calls,
    RecordingWriter recordings, CallRelay relay, CallTools tools, TwilioRecovery recovery) : ControllerBase
{
    /// <summary>
    /// 受電番号への着信か検証し、応答で使う設定を決めます。営業時間内に必要な公開版があれば AI へつなぎ、受付できない場合は案内を流して終了します。
    /// </summary>
    /// <param name="ct">着信処理を中止するためのトークン。</param>
    /// <returns>Twilio が実行する TwiML、または確認に失敗したことを示す応答。</returns>
    [HttpPost("incoming")]
    public async Task<IActionResult> Incoming(CancellationToken ct)
    {
        var form = await Verified(ct);
        if (form is null || !telephony.Accepts(form.GetValueOrDefault("AccountSid", string.Empty), form.GetValueOrDefault("To", string.Empty)) ||
            form.GetValueOrDefault("CallSid") is not { } id || !Telephony.IsCallId(id))
        {
            return Unauthorized();
        }

        var current = await settings.Current(ct);
        var call = await calls.Start(id, form.GetValueOrDefault("From", string.Empty), current, ct, form.GetValueOrDefault("ForwardedFrom"));
        var pinned = call.PublicationId == current.Id ? current : await settings.Get(call.PublicationId, ct);
        await recordings.Register(call, ct);
        if (Reception.Blocked(pinned.Settings, call.From))
        {
            await calls.Update(id, Reception.Reject, ct);
            var rejected = new VoiceResponse();
            rejected.Reject();
            return Xml(rejected);
        }

        if (Reception.Closed(pinned, call.Started) is { } closed)
        {
            await calls.Update(
                id,
                old => old.Ended is not null ? old : old with
                {
                    Status = closed.Status,
                    Ended = DateTimeOffset.UtcNow,
                    RecordingReady = true,
                },
                ct);
            var response = new VoiceResponse();
            response.Say(closed.Message, language: Say.LanguageEnum.JaJp);
            response.Hangup();
            return Xml(response);
        }

        if (call.Ended is not null || call.Status != "starting")
        {
            return Xml(new VoiceResponse());
        }

        return Xml(await recovery.Open(id, Reception.Notice(pinned.Settings, call.Record, telephony.Browser), null, ct));
    }

    /// <summary>直前の Stream の後に Twilio が実行した署名付き通知だけを受け付けます。</summary>
    /// <param name="attempt">同じ着信で前の通知を再利用させないための識別子。</param>
    /// <param name="ct">受信処理の中止。</param>
    /// <returns>継続中の親通話に対する TwiML。</returns>
    [HttpPost("recover")]
    public async Task<IActionResult> Recover([FromQuery] string attempt, CancellationToken ct)
    {
        var form = await Verified(ct);
        if (form == null || form.GetValueOrDefault("CallSid") is not { } id || !Telephony.IsCallId(id) ||
            !telephony.Accepts(form["AccountSid"], form.GetValueOrDefault("To", string.Empty)))
        {
            return Unauthorized();
        }

        if (form.GetValueOrDefault("CallStatus") != "in-progress" || await calls.Get(id, ct) == null)
        {
            return Xml(new VoiceResponse());
        }

        return Xml(await recovery.Redirect(id, attempt, ct));
    }

    /// <summary>
    /// Twilio が通知する WebSocket の認証を確認し、発信者の音声と AI の応答を中継します。
    /// </summary>
    /// <param name="ct">HTTP 接続が閉じられたときに中継を停止するトークン。</param>
    /// <returns>通話の音声接続が終了するまでのタスク。</returns>
    [HttpGet("media")]
    public async Task Media(CancellationToken ct)
    {
        if (!HttpContext.WebSockets.IsWebSocketRequest || !telephony.Validate(Request, []))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var ws = await HttpContext.WebSockets.AcceptWebSocketAsync();
        await relay.Run(ws, ct);
    }

    /// <summary>
    /// 部署への呼び出しが終わった結果を反映します。話中や無応答で元の通話が続いている場合は、同じ履歴で AI に戻します。
    /// </summary>
    /// <param name="attempt">コールバックに含まれる転送試行の識別子。</param>
    /// <param name="ct">履歴の更新を中止するためのトークン。</param>
    /// <returns>AI への復帰または通話終了を指示する TwiML。</returns>
    [HttpPost("dial-result")]
    public async Task<IActionResult> DialResult([FromQuery] string attempt, CancellationToken ct)
    {
        var form = await Verified(ct);
        if (form is null || form.GetValueOrDefault("CallSid") is not { } id || !Telephony.IsCallId(id))
        {
            return Unauthorized();
        }

        var call = await calls.Get(id, ct);
        if (call is null || call.Transfers.LastOrDefault()?.Id != attempt)
        {
            return NotFound();
        }

        var result = form.GetValueOrDefault("DialCallStatus", "failed");
        TransferMetrics.Mark("webhook", "twilio");
        var updated = await tools.Complete(id, attempt, result, ct);
        TransferMetrics.Mark("result.saved", "twilio");
        if (updated.Ended is null && updated.Status == "starting" && (updated.Transfers.LastOrDefault()?.Result == "operator-disconnected" ||
            (updated.Transfers.LastOrDefault()?.Answered == null && result is "busy" or "no-answer" or "failed" or "canceled")))
        {
            var notice = updated.Transfers.Last().Result == "operator-disconnected" ? "担当者との通話が切れたため、AI応答に戻ります。" : "転送先につながらなかったため、AI応答に戻ります。";
            return Xml(await recovery.Open(id, notice, attempt, ct));
        }

        var response = new VoiceResponse();
        response.Hangup();
        return Xml(response);
    }

    /// <summary>
    /// 部署側の呼び出しに応答があったことをライブ監視に反映します。元の着信と該当する試行が揃っている場合にだけ更新します。
    /// </summary>
    /// <param name="call">元の着信の CallSid。</param>
    /// <param name="attempt">応答した側を照合する転送試行の識別子。</param>
    /// <param name="ct">履歴の更新を中止するためのトークン。</param>
    /// <returns>確認済みのコールバックには内容なしの応答。</returns>
    [HttpPost("dial-status")]
    public async Task<IActionResult> DialStatus([FromQuery] string call, [FromQuery] string attempt, CancellationToken ct)
    {
        var form = await Verified(ct);
        if (form is null || !Telephony.IsCallId(call))
        {
            return Unauthorized();
        }

        if (form.GetValueOrDefault("CallStatus") == "in-progress" && await calls.Get(call, ct) is not null)
        {
            TransferMetrics.Mark("webhook", "twilio");
            await tools.Answered(call, attempt, ct);
            TransferMetrics.Mark("result.saved", "twilio");
        }

        return NoContent();
    }

    /// <summary>
    /// 元の通話全体が終わった通知を処理します。録音の接続切り替えとは独立して、履歴を終了済みとして扱えるようにします。
    /// </summary>
    /// <param name="ct">履歴の更新を中止するためのトークン。</param>
    /// <returns>確認済みのコールバックには内容なしの応答。</returns>
    [HttpPost("status")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        var form = await Verified(ct);
        if (form is null || form.GetValueOrDefault("CallSid") is not { } id || !Telephony.IsCallId(id))
        {
            return Unauthorized();
        }

        if (form.GetValueOrDefault("CallStatus") is "completed" or "busy" or "failed" or "no-answer" or "canceled" &&
            await calls.Get(id, ct) is not null)
        {
            var ended = await calls.Update(
                id,
                old => old.Ended is null ? old with
                {
                    Ended = DateTimeOffset.UtcNow,
                    Segments = MediaRecovery.CloseOpen(old.Segments, DateTimeOffset.UtcNow),
                    Status = old.Status is "transferring" or "web_connected" or "human_connected" ? "transfer_ended" : "completed",
                } : old,
                ct);
            await recovery.Close(ended, ct);
        }

        return NoContent();
    }

    private async Task<Dictionary<string, string>?> Verified(CancellationToken ct)
    {
        if (!Request.HasFormContentType)
        {
            return null;
        }

        var form = (await Request.ReadFormAsync(ct)).ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
        return telephony.Validate(Request, form) && telephony.Owns(form.GetValueOrDefault("AccountSid", string.Empty)) ? form : null;
    }

    private ContentResult Xml(VoiceResponse response) => Content(response.ToString(), "application/xml");
}
