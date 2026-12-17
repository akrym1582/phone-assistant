using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Cosmos;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;

namespace PhoneAssistant.Controllers;

/// <summary>送信先や他人の既読情報を含めず、自分の通知だけを操作します。</summary>
/// <param name="records">通知と機能設定の保存先。</param>
[ApiController]
[Authorize(Policy = "View")]
[Route("api/notifications")]
public sealed class NotificationController(IRecords records) : ControllerBase
{
    /// <summary>未読数と指定した位置からの通知を新しい順に返します。</summary>
    /// <param name="ct">中断要求。</param>
    /// <param name="offset">読み飛ばす件数。</param>
    /// <returns>未読数と最大50件の一覧。</returns>
    [HttpGet]
    public async Task<ActionResult<NotificationPage>> Notifications(CancellationToken ct, int offset = 0)
    {
        if (offset < 0)
        {
            return BadRequest();
        }

        if (OperatorDesk.Identity(User) is not { } user || !(await CenterSettings.Load(records, ct)).Has("notifications"))
        {
            return new NotificationPage(false, 0, [], false);
        }

        var since = DateTimeOffset.UtcNow.AddDays(-90);
        int unread;
        NotificationRecord[] rows;
        if (records is CosmosRecords cosmos)
        {
            var count = new QueryDefinition("SELECT COUNT(1) AS data FROM c WHERE NOT ARRAY_CONTAINS(c.data.readBy, @user)").WithParameter("@user", user);
            unread = await cosmos.Query<int>("notification", count, ct).SingleOrDefaultAsync(ct);
            var page = new QueryDefinition("SELECT c.data FROM c ORDER BY c.data.created DESC OFFSET @offset LIMIT 51").WithParameter("@offset", offset);
            rows = await cosmos.Query<NotificationRecord>("notification", page, ct).ToArrayAsync(ct);
        }
        else
        {
            var all = await records.List<NotificationRecord>("notification", ct).Where(n => n.Created > since).ToArrayAsync(ct);
            unread = all.Count(n => !n.ReadBy.Contains(user));
            rows = [.. all.OrderByDescending(n => n.Created).Skip(offset).Take(51)];
        }

        return new NotificationPage(
            true,
            unread,
            [.. rows.Take(50).Select(n => new NotificationItem(n.Id, n.Created, n.Title, n.CallId, n.CaseId, n.State, n.ReadBy.Contains(user)))],
            rows.Length > 50);
    }

    /// <summary>既読を一度だけ付け、他の利用者の状態や配送結果は維持します。</summary>
    /// <param name="id">通知識別子。</param>
    /// <param name="ct">操作中断。</param>
    /// <returns>通知がなければ404。</returns>
    [HttpPost("{id}/read")]
    public async Task<IActionResult> ReadNotification(string id, CancellationToken ct)
    {
        if (Request.Headers["X-Phone-Admin"] != "1" || OperatorDesk.Identity(User) is not { } user)
        {
            return BadRequest();
        }

        if (id.Length != 64 || !id.All(char.IsAsciiHexDigitUpper) || !(await CenterSettings.Load(records, ct)).Has("notifications"))
        {
            return NotFound();
        }

        try
        {
            await records.Update<NotificationRecord>(
                "notification",
                id,
                old => old == null || old.Created <= DateTimeOffset.UtcNow.AddDays(-90) ? throw new KeyNotFoundException() :
                    old.ReadBy.Contains(user) ? old : old with { ReadBy = [.. old.ReadBy, user] },
                ct);
            return NoContent();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }
}
