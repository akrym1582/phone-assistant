using System.Text.Json;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>
/// AI から委任された検索と転送を通話の設定に照らして実行します。転送先の番号はサーバー側で解決し、AI が提示した候補と発信者の確認を使って誤接続を防ぎます。
/// </summary>
/// <param name="calls">転送試行や回答に使った根拠を残す履歴。</param>
/// <param name="telephony">確定した部署を呼び出す TwiML の作成元。</param>
/// <param name="updates">実行中の Twilio 通話に指示を適用する境界。</param>
/// <param name="ntt">契約で許可された電話転送だけを候補に含めます。</param>
public sealed class CallTools(Calls calls, Telephony telephony, ITwilioUpdates updates, NttCpaas? ntt = null)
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
        var generation = attempt == null ? null : await calls.OwnedGeneration(call, attempt, ct);
        if (attempt != null && generation == null)
        {
            return new { error = "音声接続の担当が変わりました。" };
        }

        if (publication.Settings.People.Length > 0)
        {
            var record = await calls.Get(call, ct) ?? throw new InvalidOperationException();
            var person = publication.Settings.People.FirstOrDefault(p => p.Enabled && p.Number == record.ForwardedFrom);
            var knowledge = request.Name is "search_knowledge" or "record_knowledge_use";
            if (knowledge ? person?.AllowQa == false : person?.AllowTransfer != true)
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
                returnedKnowledge.UnionWith(items.Select(i => i.Id));
                return new { candidates = items };
            case "record_knowledge_use":
                var ids = fields.GetProperty("ids").EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String)
                    .Select(id => id.GetString()!).Where(returnedKnowledge.Contains).Distinct().ToArray();
                if (ids.Length > 0)
                {
                    await calls.Update(call, current => current with { KnowledgeIds = [.. current.KnowledgeIds.Concat(ids).Distinct()] }, ct);
                }

                return new { recorded = ids };
            case "list_departments":
                var departments = publication.Settings.Departments.Where(d => Eligible(call, d)).ToArray();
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
                Status = "human_connected",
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
            transfers[index] = transfers[index] with { Result = result, Ended = DateTimeOffset.UtcNow };
            return old with
            {
                Transfers = transfers,
                Status = result == "completed" ? "transferred" : old.Ended is not null ? old.Status : "starting",
                Ended = old.Ended ?? (result == "completed" ? DateTimeOffset.UtcNow : null),
            };
        },
            ct);

    /// <summary>担当者が終了した着信を、既存の Twilio 通話更新経由で切断します。</summary>
    /// <param name="call">切断する元の着信の CallSid。</param>
    /// <param name="response">通話終了の TwiML。</param>
    /// <returns>Twilio の通話更新が終了するまでのタスク。</returns>
    internal Task EndWebCall(string call, Twilio.TwiML.VoiceResponse response) => updates.Update(call, response);

    private bool Eligible(string call, Department department) =>
        department.Enabled && (!NttCpaas.IsHistoryId(call) || ntt?.CanDial(department) == true);

    private async Task<object> Transfer(string call, Publication publication, FunctionRequest request, JsonElement fields, string? generation, CancellationToken ct)
    {
        var departmentId = fields.Text("departmentId");
        if (!fields.TryGetProperty("confirmed", out var confirmed) || confirmed.ValueKind != JsonValueKind.True ||
            (!candidates.TryGetValue(departmentId, out var listed) || listed == request.Delegation) || string.IsNullOrWhiteSpace(fields.Text("purpose")))
        {
            return new { error = "部署を照会し、発信者に転送先を確認してください。" };
        }

        var department = publication.Settings.Departments.SingleOrDefault(d => Eligible(call, d) && d.Id == departmentId);
        if (department is null)
        {
            return new { error = "有効な転送先がありません。" };
        }

        var reservation = new Transfer(
            Guid.NewGuid().ToString("N"),
            request.Delegation,
            request.CallId,
            department.Id,
            department.Name,
            department.Number,
            fields.Text("purpose"),
            DateTimeOffset.UtcNow,
            "dialing");
        var conference = NttCpaas.IsHistoryId(call);
        if (conference)
        {
            reservation = reservation with { Ntt = new("reserved", reservation.Started.AddSeconds(20)) };
        }

        var reserved = await calls.Update(
            call,
            old => old.Ended is not null || (generation != null && (old.MediaGeneration != generation || old.Status != "answering")) || (conference && (old.Status != "answering" || old.Ntt == null || old.PublicationId != publication.Id)) || old.Transfers.Any(t =>
            (t.Delegation == request.Delegation && t.ToolCall == request.CallId) || t.Result is "dialing" or "uncertain" or "answered")
                ? old : old with { Transfers = [.. old.Transfers, reservation], Status = "transferring" },
            ct);
        if (!reserved.Transfers.Any(t => t.Id == reservation.Id))
        {
            return new { status = "duplicate_or_unavailable" };
        }

        if (conference)
        {
            candidates.Clear();
            return new ConferenceTransfer(reservation);
        }

        if (department.WebReception)
        {
            return new WebTransfer(reservation);
        }

        try
        {
            await updates.Update(call, telephony.Dial(call, reservation));
            return new { status = "dialing", attempt = reservation.Id };
        }
        catch (Twilio.Exceptions.ApiException e) when (e.Status is >= 400 and < 500 && e.Status is not (408 or 429))
        {
            await Complete(call, reservation.Id, "failed", ct);
            return new { error = "転送に失敗しました。" };
        }
        catch (Exception)
        {
            await calls.Update(
                call,
                old => old with
                {
                    Transfers = [.. old.Transfers.Select(t => t.Id == reservation.Id && t.Result == "dialing" ? t with { Result = "uncertain" } : t)],
                },
                ct);
            return new { error = "転送の接続結果を確認しています。" };
        }
    }

    /// <summary>音声を止めてから発信する予約です。</summary>
    /// <param name="Attempt">公開設定から確定した宛先。</param>
    internal sealed record ConferenceTransfer(Transfer Attempt);

    /// <summary>電話発信の代わりに現在の音声中継で引き継ぐ転送試行です。</summary>
    /// <param name="Attempt">担当者の応答を記録する履歴上の転送試行。</param>
    internal sealed record WebTransfer(Transfer Attempt);
}
