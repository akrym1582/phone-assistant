using Microsoft.AspNetCore.Mvc;
using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Twilio.TwiML;
using Say = Twilio.TwiML.Voice.Say;

namespace PhoneAssistant.Controllers;

[Route("twilio")]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class TwilioController(Telephony telephony, SettingsService settings, Calls calls,
    RecordingWriter recordings, CallRelay relay, CallTools tools) : ControllerBase
{
    [HttpPost("incoming")]
    public async Task<IActionResult> Incoming(CancellationToken ct)
    {
        var form = await Verified(ct);
        if (form is null || !telephony.Accepts(form.GetValueOrDefault("AccountSid", ""), form.GetValueOrDefault("To", "")) ||
            form.GetValueOrDefault("CallSid") is not { } id || !Telephony.IsCallId(id))
        {
            return Unauthorized();
        }

        var current = await settings.Current(ct);
        var call = await calls.Start(id, form.GetValueOrDefault("From", ""), current, ct);
        var pinned = call.PublicationId == current.Id ? current : await settings.Get(call.PublicationId, ct);
        await recordings.Register(call, ct);
        if (!SettingsService.IsOpen(pinned.Settings.Hours, call.Started) || string.IsNullOrEmpty(pinned.AgentVersion))
        {
            await calls.Update(id, old => old.Ended is not null ? old : old with
            {
                Status = string.IsNullOrEmpty(pinned.AgentVersion) ? "unavailable" : "after_hours",
                Ended = DateTimeOffset.UtcNow,
                RecordingReady = true,
            }, ct);
            var response = new VoiceResponse();
            response.Say(string.IsNullOrEmpty(pinned.AgentVersion) ? "現在お電話に応答できません。" : pinned.Settings.ClosedMessage, language: Say.LanguageEnum.JaJp);
            response.Hangup();
            return Xml(response);
        }

        if (call.Ended is not null || call.Status != "starting")
        {
            return Xml(new VoiceResponse());
        }

        return Xml(telephony.Stream(id, pinned.Settings.Record ? pinned.Settings.Notice : "AIが応答します。"));
    }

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

    [HttpPost("dial-result")]
    public async Task<IActionResult> DialResult([FromQuery] string attempt, CancellationToken ct)
    {
        var form = await Verified(ct);
        if (form is null || form.GetValueOrDefault("CallSid") is not { } id || !Telephony.IsCallId(id))
        {
            return Unauthorized();
        }

        var call = await calls.Get(id, ct);
        if (call is null || !call.Transfers.Any(t => t.Id == attempt))
        {
            return NotFound();
        }

        var result = form.GetValueOrDefault("DialCallStatus", "failed");
        var updated = await tools.Complete(id, attempt, result, ct);
        if (updated.Ended is null && updated.Status == "starting" && result is "busy" or "no-answer" or "failed" or "canceled")
        {
            return Xml(telephony.Stream(id, "転送先につながらなかったため、AI応答に戻ります。"));
        }

        var response = new VoiceResponse();
        response.Hangup();
        return Xml(response);
    }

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
            await tools.Answered(call, attempt, ct);
        }

        return NoContent();
    }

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
            await calls.Update(id, old => old.Ended is null ? old with
            {
                Ended = DateTimeOffset.UtcNow,
                Status = old.Status is "transferring" or "human_connected" ? "transfer_ended" : "completed",
            } : old, ct);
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
        return telephony.Validate(Request, form) && telephony.Owns(form.GetValueOrDefault("AccountSid", "")) ? form : null;
    }

    private ContentResult Xml(VoiceResponse response) => Content(response.ToString(), "application/xml");
}
