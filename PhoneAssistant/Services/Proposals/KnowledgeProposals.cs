using System.Security.Cryptography;
using System.Text;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>日次の集計処理と編集者の審査を分離し、原文のない通話別の観測だけを更新します。</summary>
/// <param name="records">排他制御と根拠の保存先。</param>
/// <param name="settings">発話時の公開資料を確認する窓口。</param>
/// <param name="options">改善機能の有効設定。</param>
/// <param name="clock">集計と有効期限の基準。</param>
/// <param name="log">個人情報を含めない障害記録。</param>
public sealed partial class KnowledgeProposals(
    IRecords records, SettingsService settings, PhoneOptions options, TimeProvider clock, ILogger<KnowledgeProposals> log) : BackgroundService
{
    private const string Sources = "proposalSource";
    private const string Reviews = "proposalReview";

    /// <summary>本文を複製せず、公開版と検索結果を関数要求ごとに一度だけ残します。</summary>
    /// <param name="calls">履歴の保存先。</param>
    /// <param name="call">着信履歴。</param>
    /// <param name="publication">検索に使用した資料。</param>
    /// <param name="request">関数の委任。</param>
    /// <param name="query">保存前に定型化する検索語。</param>
    /// <param name="items">提示した候補。</param>
    /// <param name="ct">処理の中止。</param>
    /// <returns>結果の保存を待つタスク。</returns>
    internal static Task RecordSearch(
        Calls calls,
        string call,
        Publication publication,
        FunctionRequest request,
        string query,
        Knowledge[] items,
        CancellationToken ct)
    {
        var key = Key(request.Delegation, request.CallId);
        var at = DateTimeOffset.UtcNow;
        return Record(
            calls,
            call,
            current =>
            {
                if (current.PublicationId != publication.Id || current.KnowledgeSearches.Any(s => s.Key == key))
                {
                    return current;
                }

                var search = new KnowledgeSearch(key, publication.Id, at, ProposalAnalysis.Intent(query, publication.Knowledge), [.. items.Select(i => i.Id)], []);
                return current with { KnowledgeSearches = [.. current.KnowledgeSearches.TakeLast(63), search] };
            },
            ct);
    }

    /// <summary>明示的な採用報告を、候補を含む直近の検索だけに関連付けます。</summary>
    /// <param name="calls">履歴の保存先。</param>
    /// <param name="call">着信履歴。</param>
    /// <param name="request">関数の委任。</param>
    /// <param name="ids">採用の報告があった資料。</param>
    /// <param name="ct">処理の中止。</param>
    /// <returns>保存を待つタスク。</returns>
    internal static Task RecordUse(Calls calls, string call, FunctionRequest request, string[] ids, CancellationToken ct) =>
        request.Name != "record_knowledge_use" || ids.Length == 0 ? Task.CompletedTask : Record(
            calls,
            call,
            current =>
            {
                var searches = current.KnowledgeSearches.ToArray();
                var changed = false;
                foreach (var id in ids)
                {
                    var index = Array.FindLastIndex(searches, search => search.Candidates.Contains(id));
                    if (index >= 0 && !searches[index].Used.Contains(id))
                    {
                        searches[index] = searches[index] with { Used = [.. searches[index].Used, id] };
                        changed = true;
                    }
                }

                return changed ? current with { KnowledgeSearches = searches } : current;
            },
            ct);

    /// <summary>日付単位の排他を取得した担当だけが原通話を読み、通話 ID ごとに再計算します。</summary>
    /// <param name="ct">アプリの停止。</param>
    /// <returns>担当を取得し処理を完了した場合は真。</returns>
    internal async Task<bool> Scan(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        var lease = new Batch(day, Guid.NewGuid().ToString("N"), now.AddMinutes(5), false);
        var saved = await records.Update<Batch>(
            "center",
            "proposalBatch",
            old => old != null && ((old.Complete && old.Day >= day) || old.Until > now) ? old : lease,
            ct);
        if (saved.Owner != lease.Owner)
        {
            return false;
        }

        var center = await CenterSettings.Load(records, ct);
        var publications = new Dictionary<string, Publication>();
        var pending = new HashSet<string>();
        await foreach (var source in records.List<ProposalSource>(Sources, ct))
        {
            pending.Add(source.Id);
        }

        await foreach (var call in records.Changed(now.AddDays(-30), ct))
        {
            if (clock.GetUtcNow() >= lease.Until.AddMinutes(-1))
            {
                var renewed = lease with { Until = clock.GetUtcNow().AddMinutes(5) };
                if (await records.Update<Batch>("center", "proposalBatch", old => old == lease ? renewed : old!, ct) != renewed)
                {
                    return false;
                }

                lease = renewed;
            }

            if (!call.Record || call.Ended == null || !CallProviders.IsCallId(call.Id) || call.Started.AddDays(call.RetentionDays) <= now)
            {
                continue;
            }

            if (!publications.TryGetValue(call.PublicationId, out var publication))
            {
                publications[call.PublicationId] = publication = await settings.Get(call.PublicationId, ct);
            }

            var analysis = await records.Read<CallInsights>("insight", call.Id, ct);
            var source = ProposalAnalysis.Extract(call, publication, analysis is { Live: false } && analysis.Expires > now ? analysis : null, now);
            if (source == null)
            {
                continue;
            }

            pending.Remove(call.Id);
            await records.Update<ProposalSource>(Sources, call.Id, _ => source, ct);
            if (source.Facts.Any(f => f.Urgent))
            {
                await NotificationWorker.KnowledgeAlert(records, center, call.Id, ct);
            }
        }

        foreach (var id in pending)
        {
            await records.Delete(Sources, id, ct);
        }

        var complete = lease with { Complete = true, Until = now };
        return await records.Update<Batch>("center", "proposalBatch", old => old == lease ? complete : old!, ct) == complete;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.KnowledgeProposalsEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10), clock);
        do
        {
            try
            {
                if (await Scan(stoppingToken))
                {
                    log.LogInformation("Knowledge evidence refreshed");
                }
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Knowledge review batch deferred {Error}", error.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static string Key(params string[] values) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', values))));

    private static async Task Record(Calls calls, string call, Func<CallRecord, CallRecord> update, CancellationToken ct)
    {
        if (!CallProviders.IsCallId(call))
        {
            return;
        }

        try
        {
            using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct);
            guard.CancelAfter(TimeSpan.FromMilliseconds(250));
            await calls.Update(call, old => old.Record && old.Ended == null ? update(old) : old, guard.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // 改善用の補助記録が失敗しても、確定した検索結果は通話に返します。
        }
    }

    private sealed record Batch(DateOnly Day, string Owner, DateTimeOffset Until, bool Complete);
}
