using System.Security.Cryptography;
using System.Text;
using Microsoft.Azure.Cosmos;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>案件の発生元と人が更新した版を区別して重複や上書きを防ぎます。</summary>
/// <param name="records">案件と顧客のストア。</param>
public sealed class CaseService(IRecords records)
{
    /// <summary>二重実行でも同じ案件に対応させ、対応履歴と手作業による修正を残します。</summary>
    /// <param name="callId">着信。</param>
    /// <param name="key">同じ着信内で安定した項目別識別子。</param>
    /// <param name="title">用件。</param>
    /// <param name="priority">優先度。</param>
    /// <param name="due">確定した期限。</param>
    /// <param name="ct">中断。</param>
    /// <returns>保存完了を待つタスク。</returns>
    public async Task Create(string callId, string key, string title, string priority, DateTimeOffset? due, CancellationToken ct)
    {
        var call = await records.Read<CallRecord>("call", callId, ct);
        if (call is null)
        {
            return;
        }

        var config = await CenterSettings.Load(records, ct);
        var department = call.Transfers.LastOrDefault()?.DepartmentId ?? config.Department;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callId + ":" + key)));
        var now = DateTimeOffset.UtcNow;
        var first = new CaseHistory(now, "自動登録", "未対応", department, string.Empty, priority, due, title);
        await records.Update<CaseRecord>(
            "case",
            id,
            current => current ?? new(id, callId, key, title, priority, first.Status, department, first.Owner, Phone(call.From), now, now, due, 1, [first]),
            ct);
    }

    /// <summary>国内形式と NTT の国番号付き数字列を同じキーにします。</summary>
    /// <param name="raw">発信者番号。転送元は渡しません。</param>
    /// <returns>非通知の場合は空。</returns>
    internal static string? Phone(string raw) => SettingsService.NormalizeNumber(raw) ?? SettingsService.NormalizeNumber("+" + raw);

    /// <summary>人による更新を、編集開始時の版と更新前後の部署で検証します。</summary>
    /// <param name="edit">編集内容。</param>
    /// <param name="actor">履歴に残す操作者。</param>
    /// <param name="departments">更新可能な部署。編集者の場合は空参照。</param>
    /// <param name="ct">中断。</param>
    /// <returns>保存された案件。</returns>
    internal async Task<CaseRecord> Save(CaseEdit edit, string actor, string[]? departments, CancellationToken ct)
    {
        var call = edit.Version == 0 ? await records.Read<CallRecord>("call", edit.CallId, ct) : null;
        if (edit.Version == 0 && call is null)
        {
            throw new KeyNotFoundException();
        }

        var now = DateTimeOffset.UtcNow;
        var change = new CaseHistory(now, actor, edit.Status, edit.Department, edit.Owner, edit.Priority, edit.Due, edit.Note);
        return await records.Update<CaseRecord>("case", edit.Id, Update, ct);

        CaseRecord Update(CaseRecord? old)
        {
            if (departments is not null && (!departments.Contains(edit.Department) || (old != null && !departments.Contains(old.Department))))
            {
                throw new UnauthorizedAccessException();
            }

            if ((old?.Version ?? 0) != edit.Version || (old != null && old.CallId != edit.CallId))
            {
                throw new InvalidOperationException();
            }

            return new(
                edit.Id,
                edit.CallId,
                old?.Key ?? "manual-" + edit.Id,
                edit.Title,
                edit.Priority,
                edit.Status,
                edit.Department,
                edit.Owner,
                old is null ? Phone(call!.From) : old.Phone,
                old?.Created ?? now,
                now,
                edit.Due,
                edit.Version + 1,
                [.. old?.History ?? [], change]);
        }
    }

    /// <summary>発信者番号だけで履歴や対応中の用件を照合します。</summary>
    /// <param name="call">元の着信。</param>
    /// <param name="config">利用可能な業務機能。</param>
    /// <param name="ct">中断。</param>
    /// <returns>画面表示に必要な発信者の情報。</returns>
    internal async Task<object> Lookup(CallRecord call, CenterSettings config, CancellationToken ct)
    {
        var phone = Phone(call.From);
        List<CustomerRecord> matches = [];
        List<CaseRecord> open = [];
        var count = 0;
        if (phone != null && config.Has("customers"))
        {
            var customers = records is CosmosRecords cosmos
                ? cosmos.Query<CustomerRecord>("customer", new QueryDefinition("SELECT c.data FROM c WHERE ARRAY_CONTAINS(c.data.phones,@number)").WithParameter("@number", phone), ct)
                : records.List<CustomerRecord>("customer", ct);
            await foreach (var customer in customers)
            {
                if (customer.Phones.Contains(phone))
                {
                    matches.Add(customer);
                }
            }
        }

        if (phone != null && config.Has("repeat"))
        {
            var since = call.Started.AddHours(-config.RepeatHours);
            var previous = records is CosmosRecords cosmos
                ? cosmos.QueryStored<CallRecord>("call", new QueryDefinition("SELECT c.data FROM c WHERE c.data.started >= @since").WithParameter("@since", since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss")), ct)
                : records.List<CallRecord>("call", ct);
            await foreach (var item in previous)
            {
                if (item.Started >= since && item.Started <= call.Started && Phone(item.From) == phone)
                {
                    count++;
                }
            }

            var cases = records is CosmosRecords db
                ? db.Query<CaseRecord>("case", new QueryDefinition("SELECT c.data FROM c WHERE c.data.phone = @number").WithParameter("@number", phone), ct)
                : records.List<CaseRecord>("case", ct);
            await foreach (var item in cases)
            {
                if (item.Phone == phone && item.Status is "未対応" or "対応中")
                {
                    open.Add(item);
                }
            }
        }

        return new { phone, matches, open, count, candidate = config.Has("customers") ? call.Assessment?.Caller : null, config.Department };
    }
}
