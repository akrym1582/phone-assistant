using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;

namespace PhoneAssistant.Controllers;

/// <summary>公開中の担当部署に基づき案件編集を許可します。</summary>
/// <param name="records">データ保存先。</param>
/// <param name="cases">業務処理。</param>
/// <param name="desk">現在の受電担当者。</param>
[ApiController]
[Authorize(Policy = "View")]
[Route("api")]
public sealed class CasesController(IRecords records, CaseService cases, OperatorDesk desk) : ControllerBase
{
    /// <summary>閲覧者の更新可能範囲と指定ページの案件を返します。</summary>
    /// <param name="before">前ページ末尾の識別子。</param>
    /// <param name="id">通知から個別表示する案件。</param>
    /// <param name="ct">中断。</param>
    /// <returns>案件と更新権限。</returns>
    [HttpGet("cases")]
    public async Task<IActionResult> Cases(string? before, string? id, CancellationToken ct)
    {
        var config = await CenterSettings.Load(records, ct);
        var enabled = config.Features.Any(key => key is "callback" or "cases" or "promises" or "risk" or "fallback");
        CaseRecord[] items = [];
        if (enabled && id != null)
        {
            if (Valid(id) && await records.Read<CaseRecord>("case", id, ct) is { } value)
            {
                items = [value];
            }
        }
        else if (enabled)
        {
            items = await records.Page<CaseRecord>("case", before ?? string.Empty, 50, ct);
        }

        var since = DateTimeOffset.UtcNow.AddDays(-365);
        var visible = items.Where(item => item.Status is "未対応" or "対応中" || item.Updated > since);
        return Ok(new { enabled, items = visible, departments = await Departments(ct), next = items.Length == 50 ? items[^1].Id : null });
    }

    /// <summary>活動中の案件だけを数えます。</summary>
    /// <param name="ct">中断。</param>
    /// <returns>状態ごとの件数。</returns>
    [HttpGet("cases/summary")]
    public async Task<IActionResult> Summary(CancellationToken ct)
    {
        if (!(await CenterSettings.Load(records, ct)).Features.Any(key => key is "callback" or "cases" or "promises" or "risk" or "fallback"))
        {
            return Ok(new { });
        }

        var counts = new Dictionary<string, int> { ["未対応"] = 0, ["対応中"] = 0, ["折り返し待ち"] = 0, ["期限超過"] = 0, ["高リスク"] = 0 };
        var active = records is CosmosRecords cosmos
            ? cosmos.Query<CaseRecord>("case", new Microsoft.Azure.Cosmos.QueryDefinition("SELECT c.data FROM c WHERE c.data.status IN ('未対応','対応中')"), ct)
            : records.List<CaseRecord>("case", ct);
        var now = DateTimeOffset.UtcNow;
        await foreach (var entry in active)
        {
            if (entry.Status is "未対応" or "対応中")
            {
                counts[entry.Status]++;
                counts["折り返し待ち"] += entry.Key == "callback" ? 1 : 0;
                counts["期限超過"] += entry.Due < now ? 1 : 0;
                counts["高リスク"] += entry.Priority == "緊急" ? 1 : 0;
            }
        }

        return Ok(counts);
    }

    /// <summary>手動登録と対応履歴の追加を行います。</summary>
    /// <param name="edit">対応内容。</param>
    /// <param name="ct">中断。</param>
    /// <returns>競合時は再読み込みを要求します。</returns>
    [HttpPut("cases")]
    public async Task<ActionResult<CaseRecord>> SaveCase(CaseEdit edit, CancellationToken ct)
    {
        if (Request.Headers["X-Phone-Admin"] != "1" || !Valid(edit.Id) ||
            (!Telephony.IsCallId(edit.CallId) && !NttCpaas.IsHistoryId(edit.CallId)) ||
            edit.Priority is not ("緊急" or "高" or "通常") || edit.Status is not ("未対応" or "対応中" or "対応済み" or "対応不要") ||
            (edit.Status is "対応済み" or "対応不要" && string.IsNullOrWhiteSpace(edit.Note)) ||
            edit.Title.Length > 1000 || string.IsNullOrWhiteSpace(edit.Title) || edit.Note.Length > 2000 || edit.Owner.Length > 128 || edit.Department.Length > 128)
        {
            return BadRequest();
        }

        var config = await CenterSettings.Load(records, ct);
        if (!config.Has("cases") && (edit.Version == 0 || !config.Features.Any(key => key is "callback" or "promises" or "risk" or "fallback")))
        {
            return Forbid();
        }

        try
        {
            return await cases.Save(edit, User.Identity?.Name ?? "担当者", await Departments(ct), ct);
        }
        catch (InvalidOperationException)
        {
            return Conflict();
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>通話から顧客の候補と再入電情報を確認します。</summary>
    /// <param name="id">通話番号。</param>
    /// <param name="ct">中断。</param>
    /// <returns>確認候補。複数一致は確定しません。</returns>
    [HttpGet("cases/caller/{id}")]
    public async Task<IActionResult> Caller(string id, CancellationToken ct)
    {
        if ((!Telephony.IsCallId(id) && !NttCpaas.IsHistoryId(id)) || await records.Read<CallRecord>("call", id, ct) is not { } call)
        {
            return NotFound();
        }

        var config = await CenterSettings.Load(records, ct);
        return Ok(new
        {
            data = await cases.Lookup(call, config, ct),
            departments = await Departments(ct),
            manual = config.Has("cases"),
            register = config.Has("customers") && User.IsInRole("Phone.Editor"),
        });
    }

    /// <summary>顧客台帳を読み込みます。</summary>
    /// <param name="before">前ページ末尾の識別子。</param>
    /// <param name="ct">中断。</param>
    /// <returns>台帳と編集可否。</returns>
    [HttpGet("customers")]
    public async Task<IActionResult> Customers(string? before, CancellationToken ct)
    {
        var enabled = (await CenterSettings.Load(records, ct)).Has("customers");
        CustomerRecord[] items = enabled ? await records.Page<CustomerRecord>("customer", before ?? string.Empty, 50, ct) : [];
        return Ok(new { enabled, items, edit = User.IsInRole("Phone.Editor"), next = items.Length == 50 ? items[^1].Id : null });
    }

    /// <summary>番号を正規化して顧客の登録を確定します。</summary>
    /// <param name="edit">人が確認した内容。</param>
    /// <param name="ct">中断。</param>
    /// <returns>保存後の顧客情報。</returns>
    [HttpPut("customers")]
    [Authorize(Policy = "Edit")]
    public async Task<ActionResult<CustomerRecord>> SaveCustomer(CustomerEdit edit, CancellationToken ct)
    {
        var phones = edit.Phones.Select(CaseService.Phone).Distinct().ToArray();
        if (Request.Headers["X-Phone-Admin"] != "1" || !Valid(edit.Id) || phones.Length is 0 or > 20 || phones.Contains(null) ||
            (string.IsNullOrWhiteSpace(edit.Company) && string.IsNullOrWhiteSpace(edit.Name)) ||
            edit.Note.Length > 2000 || edit.Company.Length + edit.Name.Length + edit.Department.Length > 512 ||
            !(await CenterSettings.Load(records, ct)).Has("customers"))
        {
            return BadRequest();
        }

        var value = new CustomerRecord(edit.Id, edit.Company, edit.Name, edit.Department, phones!, edit.Note, edit.Version + 1);
        try
        {
            return await records.Update<CustomerRecord>("customer", edit.Id, prior => (prior?.Version ?? 0) == edit.Version ? value : throw new InvalidOperationException(), ct);
        }
        catch (InvalidOperationException)
        {
            return Conflict();
        }
    }

    /// <summary>編集者が確認して台帳から削除します。</summary>
    /// <param name="id">削除する顧客。</param>
    /// <param name="ct">中断。</param>
    /// <returns>削除結果。</returns>
    [HttpDelete("customers/{id}")]
    [Authorize(Policy = "Edit")]
    public async Task<IActionResult> DeleteCustomer(string id, CancellationToken ct)
    {
        if (Request.Headers["X-Phone-Admin"] != "1" || !Valid(id) || !(await CenterSettings.Load(records, ct)).Has("customers"))
        {
            return BadRequest();
        }

        await records.Delete("customer", id, ct);
        return NoContent();
    }

    private static bool Valid(string id) => Regex.IsMatch(id, @"\A(?:[0-9a-fA-F]{32}|[0-9a-fA-F]{64})\z");

    private async Task<string[]?> Departments(CancellationToken ct) =>
        User.IsInRole("Phone.Editor") ? null : OperatorDesk.Identity(User) is { } actor ? await desk.Departments(actor, ct) : [];
}
