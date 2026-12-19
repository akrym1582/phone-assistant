using System.Text.Json;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>
/// AI から委任された検索と転送を通話の設定に照らして実行します。転送先の番号はサーバー側で解決し、AI が提示した候補と発信者の確認を使って誤接続を防ぎます。
/// </summary>
/// <param name="calls">転送試行や回答に使った根拠を残す履歴。</param>
/// <param name="providers">着信元に対応する転送操作の選択先。</param>
/// <param name="options">ナレッジ検索の根拠を記録する機能の設定。</param>
public sealed class CallTools(Calls calls, CallProviders providers, PhoneOptions? options = null)
{
    private readonly Dictionary<string, string> candidates = new(StringComparer.Ordinal);
    private readonly HashSet<string> returnedKnowledge = new(StringComparer.Ordinal);

    /// <summary>
    /// 完了済みの委任から渡された関数を処理します。検索結果が出ただけではナレッジ利用として数えず、実際に採用した資料を別途記録します。
    /// </summary>
    /// <param name="call">操作を行う元の着信の CallSid。</param>
    /// <param name="publication">同じ通話を通して使用する公開版。</param>
    /// <param name="request">委任と関数呼び出しを特定できる要求。</param>
    /// <param name="ct">外部連携や記録更新を中止するためのトークン。</param>
    /// <param name="attempt">電話の音声接続を受理した試行。旧接続からの操作を拒否します。</param>
    /// <returns>委任側が応対を続けるための結果またはエラー情報。</returns>
    public async Task<object> Execute(string call, Publication publication, FunctionRequest request, CancellationToken ct, string? attempt = null)
    {
        var line = NttCpaas.IsHistoryId(call) ? "ntt" : "twilio";
        using var trace = request.Name == "request_transfer" ? TransferMetrics.Trace("transfer.request", call) : null;
        var generation = attempt == null ? null : await TransferMetrics.Measure("ownership", () => calls.OwnedGeneration(call, attempt, ct), line, "tool");
        if (attempt != null && generation == null)
        {
            return new { error = "音声接続の担当が変わりました。" };
        }

        if (publication.Settings.People.Length > 0 || publication.Settings.UnknownForwarder != null)
        {
            var record = await TransferMetrics.Measure("history", () => calls.Get(call, ct), line, "tool") ?? throw new InvalidOperationException();
            var rules = publication.Settings.Resolve(record.ForwardedFrom).Rules;
            var knowledge = request.Name is "search_knowledge" or "record_knowledge_use";
            if (knowledge ? !rules.AllowQa : !rules.AllowTransfer)
            {
                return new { error = "この機能は利用できません。伝言を受け付けてください。" };
            }
        }

        using var json = JsonDocument.Parse(request.Arguments);
        var fields = json.RootElement;
        switch (request.Name)
        {
            case "search_knowledge":
                var items = SettingsService.Search(publication.Knowledge, fields.Text("query"));
                if (options?.KnowledgeProposalsEnabled == true)
                {
                    await KnowledgeProposals.RecordSearch(calls, call, publication, request, fields.Text("query"), items, ct);
                }

                returnedKnowledge.UnionWith(items.Select(i => i.Id));
                return new { candidates = items };
            case "record_knowledge_use":
                var ids = fields.GetProperty("ids").EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String)
                    .Select(id => id.GetString()!).Where(returnedKnowledge.Contains).Distinct().ToArray();
                if (ids.Length > 0)
                {
                    await calls.Update(call, current => current with { KnowledgeIds = [.. current.KnowledgeIds.Concat(ids).Distinct()] }, ct);
                }

                if (options?.KnowledgeProposalsEnabled == true)
                {
                    await KnowledgeProposals.RecordUse(calls, call, request, ids, ct);
                }

                return new { recorded = ids };
            case "list_departments":
                var route = providers.For(call);
                Department[] departments = route == null ? [] : publication.Settings.Departments.Select(route.Resolve).OfType<Department>().ToArray();
                foreach (var candidate in departments)
                {
                    candidates[candidate.Id] = request.Delegation;
                }

                return new { departments = departments.Select(d => new { d.Id, d.Name, d.Description, d.Examples }) };
            case "request_transfer":
                return await Transfer(call, publication, request, fields, generation, ct);
            default:
                return new { error = "未定義の関数です。" };
        }
    }

    /// <summary>
    /// 部署側が電話に出た報告を、終了前の該当する転送試行だけに反映します。古い試行の遅延通知が現在の通話を変更しないようにします。
    /// </summary>
    /// <param name="call">元の着信の CallSid。</param>
    /// <param name="attempt">通知が対象とする転送試行の識別子。</param>
    /// <param name="ct">履歴の変更を中止するためのトークン。</param>
    /// <returns>応答の状態を反映した履歴。</returns>
    public Task<CallRecord> Answered(string call, string attempt, CancellationToken ct) =>
        calls.Update(
            call,
            old =>
        {
            var current = old.Transfers.LastOrDefault();
            if (old.Ended is not null || current is null || current.Id != attempt || current.Ended is not null || current.Answered is not null)
            {
                return old;
            }

            return old with
            {
                Status = current.WebIdentity == null ? "human_connected" : "web_connected",
                Segments = BrowserSegments(old, current, DateTimeOffset.UtcNow, null),
                Transfers = [.. old.Transfers.Select(t => t.Id == attempt
                    ? t with { Result = "answered", Answered = DateTimeOffset.UtcNow } : t)],
            };
        },
            ct);

    /// <summary>
    /// 転送試行の結果を確定し、通話が終了したのか、発信者を AI に戻せるのかを履歴から判定できるようにします。
    /// </summary>
    /// <param name="call">元の着信の CallSid。</param>
    /// <param name="attempt">結果が届いた転送試行の識別子。</param>
    /// <param name="result">Twilio が返した呼び出し結果。</param>
    /// <param name="ct">履歴の変更を中止するためのトークン。</param>
    /// <returns>転送結果を反映した通話履歴。</returns>
    public Task<CallRecord> Complete(string call, string attempt, string result, CancellationToken ct) =>
        calls.Update(
            call,
            old =>
        {
            var index = Array.FindIndex(old.Transfers, t => t.Id == attempt && t.Ended is null);
            if (index < 0)
            {
                return old;
            }

            var transfers = (Transfer[])old.Transfers.Clone();
            var item = transfers[index];
            var now = DateTimeOffset.UtcNow;
            var answer = item.Answered ?? (result == "completed" ? now : (DateTimeOffset?)null);
            var resume = old.Ended == null && item.WebIdentity != null && !item.HangupRequested;
            var done = !resume && result == "completed";
            transfers[index] = item with { Result = resume && answer != null ? "operator-disconnected" : result, Ended = now, Answered = answer };
            return old with
            {
                Transfers = transfers,
                Segments = BrowserSegments(old, item, answer, now),
                Status = done ? "transferred" : old.Ended is not null ? old.Status : "starting",
                Ended = old.Ended ?? (done ? DateTimeOffset.UtcNow : null),
            };
        },
            ct);

    /// <summary>回線が応答を確認した担当者区間を登録します。</summary>
    /// <param name="call">通話。</param>
    /// <param name="item">試行。</param>
    /// <param name="answer">応答時刻。</param>
    /// <param name="end">終了時刻。</param>
    /// <returns>更新した区間。</returns>
    internal static AudioSegment[] BrowserSegments(CallRecord call, Transfer item, DateTimeOffset? answer, DateTimeOffset? end)
    {
        if (item.WebIdentity == null || answer == null)
        {
            return call.Segments;
        }

        return call.Segments.Any(s => s.Id == item.Id)
            ? [.. call.Segments.Select(s => s.Id == item.Id ? s with { Ended = end ?? s.Ended } : s)]
            : [.. call.Segments, new(item.Id, answer.Value, Ended: end, OperatorAudio: true)];
    }

    private async Task<object> Transfer(string call, Publication publication, FunctionRequest request, JsonElement fields, string? generation, CancellationToken ct)
    {
        var departmentId = fields.Text("departmentId");
        if (!fields.TryGetProperty("confirmed", out var confirmed) || confirmed.ValueKind != JsonValueKind.True ||
            (!candidates.TryGetValue(departmentId, out var listed) || listed == request.Delegation) || string.IsNullOrWhiteSpace(fields.Text("purpose")))
        {
            return new { error = "部署を照会し、発信者に転送先を確認してください。" };
        }

        var provider = providers.For(call);
        var department = publication.Settings.Departments.Where(d => d.Id == departmentId).Select(d => provider?.Resolve(d)).SingleOrDefault();
        if (provider == null || department == null)
        {
            return new { error = "有効な転送先がありません。" };
        }

        var transfer = new Transfer(
            Guid.NewGuid().ToString("N"),
            request.Delegation,
            request.CallId,
            department.Id,
            department.Name,
            department.WebReception ? string.Empty : department.Number,
            fields.Text("purpose"),
            DateTimeOffset.UtcNow,
            "dialing");
        var reservation = department.WebReception ? transfer : provider.Prepare(transfer);
        var route = department.WebReception ? "web" : "phone";
        var line = NttCpaas.IsHistoryId(call) ? "ntt" : "twilio";
        using var span = TransferMetrics.Trace("transfer.reserve", call, reservation.Id);
        var reserved = await TransferMetrics.Measure(
            "reservation",
            () => calls.Update(
                call,
                old => TransferPolicy.CanReserve(old, reservation, generation) && provider.CanReserve(old, publication)
                    ? old with { Transfers = [.. old.Transfers, reservation], Status = "transferring" } : old,
                ct),
            line,
            route);
        if (!reserved.Transfers.Any(t => t.Id == reservation.Id))
        {
            return new { status = "duplicate_or_unavailable" };
        }

        var action = department.WebReception ? TransferAction.Web : await provider.Start(call, reservation, ct);
        TransferMetrics.Mark("dispatch", line, route, action.ToString());
        switch (action)
        {
            case TransferAction.Conference:
                candidates.Clear();
                return new ConferenceTransfer(reservation);
            case TransferAction.Web:
                candidates.Clear();
                return new WebTransfer(reservation);
            case TransferAction.Dialing:
                return new { status = "dialing", attempt = reservation.Id };
            case TransferAction.Failed:
                await Complete(call, reservation.Id, "failed", ct);
                return new { error = "転送に失敗しました。" };
        }

        // 委任期限後も結果不明を記録し、追加発信を防ぎます。
        using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await calls.Update(
            call,
            old => old with
            {
                Transfers = [.. old.Transfers.Select(t => t.Id == reservation.Id && t.Result == "dialing" ? t with { Result = "uncertain" } : t)],
            },
            persist.Token);
        return new { error = "転送の接続結果を確認しています。" };
    }

    /// <summary>音声を止めてから発信する予約です。</summary>
    /// <param name="Attempt">公開設定から確定した宛先。</param>
    internal sealed record ConferenceTransfer(Transfer Attempt);

    /// <summary>電話発信の代わりに現在の音声中継で引き継ぐ転送試行です。</summary>
    /// <param name="Attempt">担当者の応答を記録する履歴上の転送試行。</param>
    internal sealed record WebTransfer(Transfer Attempt);
}
