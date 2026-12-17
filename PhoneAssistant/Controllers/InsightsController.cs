using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;

namespace PhoneAssistant.Controllers;

/// <summary>分析の閲覧と編集者による再評価を受け付けます。</summary>
/// <param name="records">通話原文と分析の保存先。</param>
[ApiController]
[Authorize(Policy = "View")]
[Route("api/insights")]
public sealed class InsightsController(IRecords records) : ControllerBase
{
    /// <summary>通話 ID の降順に分析対象を返します。</summary>
    /// <param name="before">直前ページの末尾 ID。</param>
    /// <param name="ct">読み込みの中止。</param>
    /// <returns>最大50件の分析。</returns>
    [HttpGet]
    public async Task<CallInsights[]> Insights(string? before, CancellationToken ct)
    {
        var rows = await records.Page<CallInsights>("insight", before ?? string.Empty, 50, ct);
        return rows.Where(x => x.Expires > DateTimeOffset.UtcNow).ToArray();
    }

    /// <summary>発言の受付後に更新される分析を取得します。</summary>
    /// <param name="id">通話 ID。</param>
    /// <param name="ct">読み込みの中止。</param>
    /// <returns>未分析なら空。</returns>
    [HttpGet("{id}")]
    public async Task<ActionResult<CallInsights>> Insight(string id, CancellationToken ct)
    {
        if (!Valid(id))
        {
            return NoContent();
        }

        var result = await records.Read<CallInsights>("insight", id, ct);
        return result != null && result.Expires > DateTimeOffset.UtcNow ? result : NoContent();
    }

    /// <summary>終了した通話を最新の評価基準でやり直します。</summary>
    /// <param name="id">通話 ID。</param>
    /// <param name="ct">登録の中止。</param>
    /// <returns>分析開始要求を受け付けた場合は202。</returns>
    [HttpPost("{id}/review")]
    [Authorize(Policy = "Edit")]
    public async Task<IActionResult> Reanalyze(string id, CancellationToken ct)
    {
        if (Request.Headers["X-Phone-Admin"] != "1" || !Valid(id))
        {
            return BadRequest();
        }

        var call = await records.Read<CallRecord>("call", id, ct);
        var config = await CenterSettings.Load(records, ct);
        if (call?.Ended == null || call.Started.AddDays(call.RetentionDays) <= DateTimeOffset.UtcNow ||
            !call.Transcripts.Any(t => t.Speaker == "caller") ||
            !config.Features.Any(f => f is "risk" or "emotion" or "quality" or "faq" or "languages" or "callback" or "promises"))
        {
            return Conflict();
        }

        await records.Update<InsightJob>("insightJob", id, _ => new(id, DateTimeOffset.UtcNow, 0, true), ct);
        return Accepted();
    }

    private static bool Valid(string id) => Telephony.IsCallId(id) || NttCpaas.IsHistoryId(id);
}
