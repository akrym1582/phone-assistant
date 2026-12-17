using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Controllers;
using PhoneAssistant.Controllers;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>認証後に管理操作を記録し、認可拒否や途中終了も追跡します。</summary>
internal static class AdminAudit
{
    /// <summary>現在の閲覧要求を一覧から除外する境界。</summary>
    internal static readonly object CursorKey = new();

    /// <summary>設定公開が完了したときだけ前後の版 を受け取るキー。</summary>
    internal static readonly object PublicationKey = new();

    /// <summary>開始記録を保存してから操作を実行し、同じ記録に結果を追記します。</summary>
    /// <param name="context">認証済みの利用者とルーティング情報。</param>
    /// <param name="next">認可と管理操作を実行する後続処理。</param>
    /// <returns>結果の記録までを含むタスク。</returns>
    internal static async Task Record(HttpContext context, RequestDelegate next)
    {
        var endpoint = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
        var write = endpoint != null && context.Request.Path.StartsWithSegments("/api") &&
            !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method);
        if (context.User.Identity?.IsAuthenticated != true || endpoint is null ||
            (!write && endpoint.ActionName is not (nameof(AdminController.Publish) or nameof(AdminController.History) or
            nameof(AdminController.Detail) or nameof(AdminController.Recording) or nameof(AdminController.Audit))))
        {
            await next(context);
            return;
        }

        var records = context.RequestServices.GetRequiredService<IRecords>();
        var user = context.User;
        var actorId = user.FindFirstValue("oid") ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        var id = context.Request.RouteValues["id"] as string;
        var target = id != null && (Telephony.IsCallId(id) || NttCpaas.IsHistoryId(id)) ? id : null;
        var now = DateTimeOffset.UtcNow;
        var cursor = $"{now.UtcTicks:D19}-{Guid.NewGuid():N}";
        context.Items[CursorKey] = cursor;
        var entry = new AuditEntry(cursor, now, user.Identity?.Name ?? "不明", actorId, endpoint.ActionName, target, 0);
        await records.Update<AuditEntry>("audit", entry.Id, _ => entry, context.RequestAborted);
        var status = 500;
        try
        {
            await next(context);
            status = context.Response.StatusCode;
        }
        finally
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var result = entry with { Status = status };
                if (context.Items[PublicationKey] is (SettingsInput prior, Publication nextVersion))
                {
                    var previous = JsonSerializer.SerializeToElement(prior, DataJson.Options);
                    var current = JsonSerializer.SerializeToElement(nextVersion.Settings, DataJson.Options);
                    result = result with
                    {
                        Target = nextVersion.Id,
                        Changes = current.EnumerateObject()
                            .Where(field => !JsonElement.DeepEquals(previous.GetProperty(field.Name), field.Value))
                            .Select(field => field.Name).ToArray(),
                    };
                }

                await records.Update<AuditEntry>("audit", entry.Id, _ => result, timeout.Token);
            }
            catch (Exception ex)
            {
                context.RequestServices.GetRequiredService<ILogger<AuditEntry>>().LogError(ex, "監査結果を保存できませんでした {Id}", entry.Id);
            }
        }
    }
}
