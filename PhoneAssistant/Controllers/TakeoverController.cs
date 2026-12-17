using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;

namespace PhoneAssistant.Controllers;

/// <summary>所属と受電設定を確認し、現在の音声中継だけに手動介入を許可します。</summary>
/// <param name="desk">担当者と通話の二重取得を防ぐ窓口。</param>
/// <param name="calls">現在の転送先を取得します。</param>
/// <param name="records">共通受付と機能の設定。</param>
[ApiController]
[Authorize(Policy = "View")]
[Route("api/live/{id}/takeover")]
public sealed class TakeoverController(OperatorDesk desk, Calls calls, IRecords records) : ControllerBase
{
    /// <summary>実際に介入できる場合だけボタンを表示します。</summary>
    /// <param name="id">通話識別子。</param>
    /// <param name="ct">照合の中止。</param>
    /// <returns>介入可能な通話なら真。</returns>
    [HttpGet]
    public async Task<bool> CanTakeOver(string id, CancellationToken ct) =>
        OperatorDesk.Identity(User) is { } user && await Allowed(id, user, ct) != null;

    /// <summary>マイクが利用可能になった本人に限り一度だけ接続を許可します。</summary>
    /// <param name="id">通話識別子。</param>
    /// <param name="ct">照合の中止。</param>
    /// <returns>音声経路の試行 ID と一回限りのチケット。</returns>
    [HttpPost]
    public async Task<ActionResult<Connection>> TakeOver(string id, CancellationToken ct)
    {
        if (Request.Headers["X-Phone-Admin"] != "1" || OperatorDesk.Identity(User) is not { } user ||
            await Allowed(id, user, ct) is not { } department)
        {
            return Forbid();
        }

        var offer = await desk.TakeShared(id, department, user, ct);
        return offer is null ? Conflict() : new Connection(offer.Id, offer.Ticket!);
    }

    private async Task<string?> Allowed(string id, string user, CancellationToken ct)
    {
        if (!await desk.CanTake(id, ct))
        {
            return null;
        }

        var center = await CenterSettings.Load(records, ct);
        if (!center.Has("takeover") || !CallProviders.AllowsOperator(id, center) ||
            await calls.Get(id, ct) is not { Ended: null, Status: "answering" } call)
        {
            return null;
        }

        var department = call.Transfers.LastOrDefault()?.DepartmentId ?? center.Department;
        return (await desk.Departments(user, ct)).Contains(department) ? department : null;
    }

    /// <summary>チケットは接続直後のフレームで送信し、URL には含めません。</summary>
    /// <param name="Id">転送試行。</param>
    /// <param name="Ticket">本人専用の認証情報。</param>
    public sealed record Connection(string Id, string Ticket);
}
