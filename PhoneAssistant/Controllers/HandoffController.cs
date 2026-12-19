using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;

namespace PhoneAssistant.Controllers;

/// <summary>受話中の担当者と電話転送先の担当部署に限定して引き継ぎ資料を返します。</summary>
/// <param name="calls">現在の転送・担当者を再確認する着信履歴。</param>
/// <param name="settings">転送後の部署設定の変更を反映する公開設定。</param>
/// <param name="records">転送の補足を保持する共有ストア。</param>
/// <param name="desk">分散受電での受電権の確認先。</param>
/// <param name="options">引き継ぎの有効化状況。</param>
[ApiController]
[Authorize(Policy = "View")]
[Route("api/operator/handoffs")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HandoffController(Calls calls, SettingsService settings, IRecords records, OperatorDesk desk, PhoneOptions options) : ControllerBase
{
    /// <summary>Web 受話時は応答者と試行を確認し、電話転送時は接続中の担当部署を確認します。</summary>
    /// <param name="attempt">Web 受話または手動介入の試行 ID。省略時は電話番号への転送だけが対象です。</param>
    /// <param name="ct">画面を離れたときの中止通知。</param>
    /// <returns>権限のある転送の資料だけを返し、無効時は一覧の更新を停止します。</returns>
    [HttpGet]
    public async Task<ActionResult<HandoffBrief[]>> Active([FromQuery] string? attempt, CancellationToken ct)
    {
        if (!options.HandoffEnabled || OperatorDesk.Identity(User) is not { } user)
        {
            return NoContent();
        }

        var published = await settings.Current(ct);
        var allowed = published.Settings.Departments.Where(d =>
            (attempt == null || d.WebReception) && desk.Members(d).Contains(user, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (allowed.Length == 0)
        {
            return Array.Empty<HandoffBrief>();
        }

        var rows = new List<HandoffBrief>();
        var connected = calls.Candidates("IS_NULL(c.data.ended) AND c.data.status IN ('web_connected','human_connected')", ct);
        await foreach (var call in connected)
        {
            if (call.Ended != null || call.Started.AddDays(call.RetentionDays) <= DateTimeOffset.UtcNow ||
                call.Transfers.LastOrDefault() is not { Answered: not null, Ended: null } current ||
                allowed.FirstOrDefault(d => d.Id == current.DepartmentId) is not { } department)
            {
                continue;
            }

            if (attempt != null
                ? call.Status != "web_connected" || current.Id != attempt || current.OperatorId != user || !await desk.AllowsHandoff(call, current, ct)
                : call.Status != "human_connected" || current.OperatorId != null || SettingsService.NormalizeNumber(current.Number) != SettingsService.NormalizeNumber(department.Number))
            {
                continue;
            }

            var summary = options.HandoffSummaryEnabled ? await records.Read<HandoffSummary>("handoff", current.Id, ct) : null;
            rows.Add(HandoffBrief.Create(call, current, department, summary));
        }

        return rows.ToArray();
    }
}
