using System.ComponentModel.DataAnnotations;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;

namespace PhoneAssistant.Controllers;

[ApiController]
[Authorize(Policy = "View")]
[Route("api")]
public sealed class AdminController(SettingsService settings, Calls calls, IAudioStore audio) : ControllerBase
{
    [HttpGet("identity")]
    public ActionResult<Identity> GetIdentity() => new Identity(User.Identity?.Name ?? "", User.IsInRole("Phone.Editor"));

    [HttpGet("settings")]
    public async Task<ActionResult<PublishedSettings>> GetSettings(CancellationToken ct)
    {
        var current = await settings.Current(ct);
        return new PublishedSettings(current.Id, current.KnowledgeVersion, current.AgentVersion, current.Settings);
    }

    [HttpPut("settings")]
    [Authorize(Policy = "Edit")]
    public async Task<ActionResult<PublishedSettings>> Publish(PublishSettings request, CancellationToken ct)
    {
        if (Request.Headers["X-Phone-Admin"] != "1")
        {
            return BadRequest();
        }

        try
        {
            var next = await settings.Publish(request.Settings, request.Expected, ct);
            return new PublishedSettings(next.Id, next.KnowledgeVersion, next.AgentVersion, next.Settings);
        }
        catch (PublicationConflict)
        {
            return Conflict(new ProblemDetails { Detail = "公開版が更新されました。最新の設定を読み込み直してください。" });
        }
        catch (Exception e) when (e is FormatException or YamlDotNet.Core.YamlException or CsvHelper.CsvHelperException or TimeZoneNotFoundException or ArgumentException)
        {
            return BadRequest(new ProblemDetails { Detail = "入力内容を確認してください。 " + e.Message });
        }
        catch (Exception e) when (e is HttpRequestException or Azure.Identity.AuthenticationFailedException or InvalidOperationException)
        {
            return Problem("Foundry に公開できません。現在の公開版を継続します。", statusCode: 502);
        }
    }

    [HttpGet("live")]
    public async Task<ActionResult<CallRecord[]>> Live(CancellationToken ct)
    {
        List<CallRecord> result = [];
        await foreach (var call in calls.List(ct))
        {
            if (call.Ended is null)
            {
                result.Add(call);
            }
        }

        return result.OrderByDescending(c => c.Started).ToArray();
    }

    [HttpGet("live/events")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IResult Events(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        Response.Headers["X-Accel-Buffering"] = "no";
        return TypedResults.ServerSentEvents(Changes(ct));
    }

    [HttpGet("calls")]
    public async Task<ActionResult<CallPage>> History(
        string? number, string? status, string? department, DateTimeOffset? from, DateTimeOffset? to,
        [Range(0, 10000)] int offset = 0, CancellationToken ct = default)
    {
        List<CallSummary> result = [];
        await foreach (var call in calls.List(ct))
        {
            if ((number is null || call.From.Contains(number, StringComparison.Ordinal)) &&
                (status is null || call.Status == status || call.Transfers.Any(t => t.Result == status)) &&
                (department is null || call.Transfers.Any(t => t.Name.Contains(department, StringComparison.OrdinalIgnoreCase))) &&
                (from is null || call.Started >= from) && (to is null || call.Started < to))
            {
                result.Add(new(call.Id, call.From, call.Started, call.Ended, call.Status, call.Transfers.LastOrDefault()?.Name, call.Partial));
            }
        }

        return new CallPage(result.Count, [.. result.OrderByDescending(c => c.Started).Skip(offset).Take(50)]);
    }

    [HttpGet("calls/{id}")]
    public async Task<ActionResult<CallRecord>> Detail(string id, CancellationToken ct) =>
        Telephony.IsCallId(id) && await calls.Get(id, ct) is { } call ? call : NotFound();

    [HttpGet("calls/{id}/recordings/{segment}")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> Recording(string id, string segment, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Telephony.IsCallId(id) || !Guid.TryParseExact(segment, "N", out _) || await calls.Get(id, ct) is not { } call ||
            !call.Record || call.Started.AddDays(call.RetentionDays) <= DateTimeOffset.UtcNow || !call.Segments.Any(s => s.Id == segment))
        {
            return NotFound();
        }

        return await audio.Get($"{id}/{segment}/playback.wav", ct) is { } wav
            ? File(wav, "audio/wav", enableRangeProcessing: true) : NotFound();
    }

    private async IAsyncEnumerable<SseItem<LiveChange>> Changes([EnumeratorCancellation] CancellationToken ct)
    {
        yield return new(new("", null), "reset");
        Dictionary<string, DateTimeOffset> versions = [];
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var heartbeat = 0;
        do
        {
            HashSet<string> present = [];
            await foreach (var call in calls.List(ct))
            {
                if (call.Ended is not null)
                {
                    continue;
                }

                present.Add(call.Id);
                if (!versions.TryGetValue(call.Id, out var updated) || updated != call.Updated)
                {
                    versions[call.Id] = call.Updated;
                    yield return new(new(call.Id, call), "update");
                }
            }

            foreach (var id in versions.Keys.Where(id => !present.Contains(id)).ToArray())
            {
                versions.Remove(id);
                yield return new(new(id, null), "update");
            }

            if (++heartbeat % 10 == 0)
            {
                yield return new(new("", null), "heartbeat");
            }
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    public sealed record Identity(string Name, bool CanEdit);
    public sealed record PublishedSettings(string Id, string KnowledgeVersion, string AgentVersion, SettingsInput Settings);
    public sealed record PublishSettings(string Expected, SettingsInput Settings);
    public sealed record CallSummary(string Id, string From, DateTimeOffset Started, DateTimeOffset? Ended, string Status, string? Department, bool Partial);
    public sealed record CallPage(int Total, CallSummary[] Items);
}
