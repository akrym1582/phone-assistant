using System.Net.Mail;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;

namespace PhoneAssistant.Controllers;

/// <summary>受電設定の公開と独立して業務機能の利用を切り替えます。</summary>
/// <param name="records">設定ストア。</param>
/// <param name="settings">公開済み部署の照合先。</param>
[ApiController]
[Authorize(Policy = "View")]
[Route("api/center")]
public sealed class CenterController(IRecords records, SettingsService settings) : ControllerBase
{
    private static readonly string[] Features = ["cases", "callback", "customers", "repeat", "notifications", "escalation", "takeover", "nttTakeover", "fallback", "emotion", "risk", "quality", "faq", "promises", "languages", "assist"];

    /// <summary>通知先と内部指示は編集者だけに返します。</summary>
    /// <param name="ct">取得の中断。</param>
    /// <returns>現在の利用設定。</returns>
    [HttpGet]
    public async Task<CenterSettings> Center(CancellationToken ct)
    {
        var current = await CenterSettings.Load(records, ct);
        return User.IsInRole("Phone.Editor") ? current : current with { Supervisor = string.Empty, DepartmentEmails = [], Rubric = string.Empty };
    }

    /// <summary>ダッシュボードで開く再入電と音声接続障害を、文字起こしを含めず集計します。</summary>
    /// <param name="ct">集計の中止。</param>
    /// <returns>同じ番号からの二件目以降の着信と AI 接続障害の一覧。</returns>
    [HttpGet("activity")]
    public async Task<IActionResult> Activity(CancellationToken ct)
    {
        var config = await CenterSettings.Load(records, ct);
        var since = DateTimeOffset.UtcNow.AddHours(-config.RepeatHours);
        var query = new Microsoft.Azure.Cosmos.QueryDefinition(
            """SELECT { "id": c.id, "number": c.data["from"], "started": c.data.started, "disconnects": c.data.disconnects } AS data FROM c WHERE c.data.started >= @since""")
            .WithParameter("@since", since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss"));
        var rows = records is CosmosRecords db
            ? db.Query<ActivityRow>("call", query, ct)
            : records.List<CallRecord>("call", ct).Select(c => new ActivityRow(c.Id, c.From, c.Started, c.Disconnects));
        var recent = await rows.Where(c => c.Started >= since).OrderBy(c => c.Started).ToArrayAsync(ct);
        var seen = new HashSet<string>();
        var repeat = recent.Where(c => config.Has("repeat") && CaseService.Phone(c.Number) is { } phone && !seen.Add(phone)).ToArray();
        var faults = recent.Where(c => c.Disconnects.Any(d => d.Connection == "foundry")).ToArray();
        return Ok(new { hours = config.RepeatHours, repeat = Summary(repeat), faults = Summary(faults) });

        static object Summary(ActivityRow[] calls) => new
        {
            count = calls.Length,
            calls = calls.Reverse().Take(20).Select(c => new { c.Id, c.Number, c.Started }),
        };
    }

    /// <summary>既存部署を確認し、他の管理者が保存していない場合のみ更新します。</summary>
    /// <param name="input">編集開始時の版と機能設定。</param>
    /// <param name="ct">保存の中断。</param>
    /// <returns>更新済みの設定または競合。</returns>
    [HttpPut]
    [Authorize(Policy = "Edit")]
    public async Task<ActionResult<CenterSettings>> ConfigureCenter(CenterSettings input, CancellationToken ct)
    {
        var departments = (await settings.Current(ct)).Settings.Departments.Select(d => d.Id).ToHashSet();
        if (input.Features.Except(Features).Any() || input.Languages.Any(x => x is not ("en-US" or "zh-CN" or "ko-KR")) ||
            input.DelayMinutes is < 1 or > 10080 || input.RepeatHours is < 1 or > 720 || input.Rubric.Length > 2000 ||
            (input.Department.Length > 0 && !departments.Contains(input.Department)) ||
            input.DepartmentEmails.Keys.Except(departments).Any() ||
            input.DepartmentEmails.Values.Append(input.Supervisor).Any(x => x != string.Empty && (!MailAddress.TryCreate(x, out var mail) || mail.Address != x)) ||
            (input.Has("nttTakeover") && !input.Has("takeover")) ||
            (!input.Has("cases") && input.Features.Intersect(["callback", "promises", "escalation"]).Any()))
        {
            return BadRequest("部署・通知先・機能の依存関係を確認してください。");
        }

        var next = input with { Version = input.Version + 1 };
        var result = await records.Update<CenterSettings>(
            "center",
            "settings",
            current => (current?.Version ?? 0) == input.Version ? next : current ?? new(0, [], [], string.Empty, string.Empty, 30, 24, string.Empty),
            ct);
        return ReferenceEquals(result, next) ? next : Conflict();
    }

    private sealed record ActivityRow(string Id, string Number, DateTimeOffset Started, Disconnect[] Disconnects);
}
