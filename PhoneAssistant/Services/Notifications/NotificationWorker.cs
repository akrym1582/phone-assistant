using System.Net;
using System.Security.Cryptography;
using System.Text;
using Azure.Core;
using Microsoft.Azure.Cosmos;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>案件を監視し、通話処理の外で通知の送信権を確保してから配送します。</summary>
/// <param name="records">案件と通知を保存するストア。</param>
/// <param name="settings">営業時間の取得元。</param>
/// <param name="options">送信元と公開 URL。</param>
/// <param name="credential">Graph 用資格情報。</param>
/// <param name="clients">Graph 接続の作成元。</param>
/// <param name="log">障害種別のみを記録するログ。</param>
public sealed class NotificationWorker(
    IRecords records, SettingsService settings, PhoneOptions options, [FromKeyedServices("Graph")] TokenCredential credential,
    IHttpClientFactory clients, ILogger<NotificationWorker> log) : BackgroundService
{
    /// <summary>緊急事象は休業日も通知対象とし、ライブ検知と通話終了時の重複を防ぎます。</summary>
    /// <param name="records">通知ストア。</param>
    /// <param name="center">通知の公開設定。</param>
    /// <param name="callId">通話識別子。</param>
    /// <param name="ct">中断要求。</param>
    /// <param name="fault">AI 障害の場合は真。</param>
    /// <returns>通知の保存までを待つタスク。</returns>
    internal static Task Alert(IRecords records, CenterSettings center, string callId, CancellationToken ct, bool fault = false) =>
        Enqueue(records, center, fault ? "AI 接続障害" : "高リスクの受電", callId, null, center.Supervisor, ct);

    /// <summary>重大な誤案内の疑いは、同じ通話で一度だけ管理者の確認を求めます。</summary>
    /// <param name="records">通知の保存先。</param>
    /// <param name="center">通知の許可と送信先。</param>
    /// <param name="callId">受電履歴のキー。</param>
    /// <param name="ct">作成中止の通知。</param>
    /// <returns>通知登録を待つタスク。</returns>
    internal static Task KnowledgeAlert(IRecords records, CenterSettings center, string callId, CancellationToken ct) =>
        Enqueue(records, center, "重大な誤案内の疑い", callId, null, center.Supervisor, ct);

    /// <summary>営業開始前の待ち時間や休日を除外して、現在までの直近の営業分数を巻き戻します。</summary>
    /// <param name="publication">営業時間と休業期間。</param>
    /// <param name="now">今回の判定時刻。</param>
    /// <param name="minutes">警告までの営業分数。</param>
    /// <returns>この時刻より前の案件は通知対象。休業中は対象なし。</returns>
    internal static DateTimeOffset Cutoff(Publication publication, DateTimeOffset now, int minutes)
    {
        if (Reception.Closed(publication, now) != null)
        {
            return DateTimeOffset.MinValue;
        }

        var current = now;
        while (minutes > 0 && current > now.AddDays(-90))
        {
            current = current.AddMinutes(-1);
            if (Reception.Closed(publication, current) == null)
            {
                minutes--;
            }
        }

        return minutes == 0 ? current : DateTimeOffset.MinValue;
    }

    /// <summary>期限を変更した場合は新しい期限に対して一度ずつ通知します。</summary>
    /// <param name="item">現在の案件。</param>
    /// <param name="center">通知先と待ち時間。</param>
    /// <param name="now">判定日時。</param>
    /// <param name="delay">未対応を検出する境界。</param>
    /// <param name="overdue">期限超過の継続を検出する境界。</param>
    /// <param name="ct">中止通知。</param>
    /// <returns>条件に合った事象を保存するタスク。</returns>
    internal async Task Evaluate(CaseRecord item, CenterSettings center, DateTimeOffset now, DateTimeOffset delay, DateTimeOffset overdue, CancellationToken ct)
    {
        if (item.Status is "対応済み" or "対応不要")
        {
            return;
        }

        var urgent = item.Priority == "緊急";
        var team = center.DepartmentEmails.GetValueOrDefault(item.Department);
        team = string.IsNullOrWhiteSpace(team) ? center.Supervisor : team;
        if (item.Created > now.AddDays(-90))
        {
            if (item.Key is "fault" or "risk" or "live-risk")
            {
                await Enqueue(records, center, item.Key == "fault" ? "AI 接続障害" : "高リスクの受電", item.CallId, item, center.Supervisor, ct);
            }
            else if (item.Key == "callback")
            {
                await Enqueue(records, center, "折り返し依頼", item.CallId, item, team, ct);
            }
        }

        if (!center.Has("escalation") || (!urgent && delay == DateTimeOffset.MinValue))
        {
            return;
        }

        if (item.Status == "未対応" && item.Created > now.AddDays(-90) && item.Created <= (urgent ? now.AddMinutes(-center.DelayMinutes) : delay))
        {
            await Enqueue(records, center, "未対応の案件", item.CallId, item, team, ct);
        }

        if (item.Due is { } due && due <= now && due > now.AddDays(-90))
        {
            await Enqueue(records, center, "対応期限超過", item.CallId, item, team, ct, due.UtcTicks);
            if (due <= (urgent ? now.AddMinutes(-60) : overdue))
            {
                await Enqueue(records, center, "対応期限超過が継続", item.CallId, item, center.Supervisor, ct, due.UtcTicks);
            }
        }
    }

    /// <summary>送信結果が不明な場合は再実行せず、管理画面に状態を残します。</summary>
    /// <param name="item">走査時の通知。</param>
    /// <param name="ct">ホストの停止。</param>
    /// <returns>結果の永続化を待つタスク。</returns>
    internal async Task Deliver(NotificationRecord item, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (item.State is not ("pending" or "sending") || item.RetryAt > now || item.Recipient is null)
        {
            return;
        }

        var operation = Guid.NewGuid().ToString();
        var locked = await records.Update<NotificationRecord>(
            "notification",
            item.Id,
            old => old!.State != item.State || old.Attempt != item.Attempt ? old :
                old.State == "sending" ? old with { State = "unknown" } :
                old with { State = "sending", Operation = operation, Attempt = old.Attempt + 1, RetryAt = now.AddMinutes(5) },
            ct);
        if (locked.Operation != operation)
        {
            return;
        }

        var state = "pending";
        var retry = TimeSpan.FromSeconds(30);
        try
        {
            var sender = string.IsNullOrWhiteSpace(options.EmailSender) ? item.Recipient : options.EmailSender.Trim();
            var url = $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(sender)}/sendMail";
            var target = item.CaseId == null ? "history/" + item.CallId : "cases/" + item.CaseId;
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Authorization = new("Bearer", (await credential.GetTokenAsync(new(["https://graph.microsoft.com/.default"]), ct)).Token);
            request.Headers.Add("client-request-id", operation);
            request.Content = JsonContent.Create(new
            {
                message = new
                {
                    subject = $"【電話受付】{item.Title}",
                    body = new { contentType = "Text", content = $"{item.Title}\n{options.PublicOrigin.TrimEnd('/')}/#{target}" },
                    toRecipients = new[] { new { emailAddress = new { address = item.Recipient } } },
                },
            });
            using var client = clients.CreateClient("Graph");
            state = "unknown";
            using var response = await client.SendAsync(request, ct);
            state = response.StatusCode switch
            {
                HttpStatusCode.Accepted => "accepted",
                HttpStatusCode.TooManyRequests => "pending",
                >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError => "failed",
                _ => "unknown",
            };
            retry = response.Headers.RetryAfter?.Delta ?? retry;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Notification failed ({Type})", ex.GetType().Name);
        }

        await records.Update<NotificationRecord>(
            "notification",
            item.Id,
            old => old!.Operation != operation ? old : old with
            {
                State = state == "pending" && old.Attempt >= 3 ? "failed" : state,
                RetryAt = DateTimeOffset.UtcNow + retry,
            },
            ct);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await Scan(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Notification scan failed ({Type})", ex.GetType().Name);
            }
        }
    }

    private static async Task Enqueue(IRecords store, CenterSettings center, string title, string callId, CaseRecord? item, string recipient, CancellationToken ct, long deadline = 0)
    {
        if (!center.Has("notifications") && !center.Has("escalation"))
        {
            return;
        }

        var origin = title is "AI 接続障害" or "高リスクの受電" || item == null ? callId : item.Id;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{origin}|{title}|{deadline}")));
        var email = center.Has("escalation") && !string.IsNullOrWhiteSpace(recipient) ? recipient : null;
        await store.Update<NotificationRecord>(
            "notification",
            id,
            old => old == null
                ? new(id, DateTimeOffset.UtcNow, title, callId, item?.Id, [], email, email == null ? "off" : "pending")
                : old.CaseId == null && item != null ? old with { CaseId = item.Id } : old,
            ct);
    }

    private async Task Scan(CancellationToken ct)
    {
        var center = await CenterSettings.Load(records, ct);
        var now = DateTimeOffset.UtcNow;
        if (center.Has("cases") && (center.Has("notifications") || center.Has("escalation")))
        {
            var version = await settings.Current(ct);
            var delay = Cutoff(version, now, center.DelayMinutes);
            var overdue = Cutoff(version, now, 60);
            var cases = records is CosmosRecords db
                ? db.Query<CaseRecord>("case", new QueryDefinition("SELECT c.data FROM c WHERE c.data.status IN ('未対応', '対応中')"), ct)
                : records.List<CaseRecord>("case", ct);
            await foreach (var item in cases)
            {
                await Evaluate(item, center, now, delay, overdue, ct);
            }
        }

        if (!center.Has("escalation") && (records is CosmosRecords || !center.Has("notifications")))
        {
            return;
        }

        var notifications = records is CosmosRecords cosmos
            ? cosmos.Query<NotificationRecord>("notification", new QueryDefinition("SELECT c.data FROM c WHERE c.data.state IN ('pending', 'sending')"), ct)
            : records.List<NotificationRecord>("notification", ct);
        await foreach (var notification in notifications)
        {
            if (center.Has("escalation"))
            {
                await Deliver(notification, ct);
            }
        }
    }
}
