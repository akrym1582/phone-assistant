using Microsoft.Azure.Cosmos;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace PhoneAssistant.Services;

/// <summary>通話が残っている根拠だけを集計し、審査と公開を別の操作にします。</summary>
public sealed partial class KnowledgeProposals
{
    /// <summary>公開前に変更先とシナリオを確かめ、通話の版比較用に合格した審査版を残します。</summary>
    /// <param name="store">審査の保存先。</param>
    /// <param name="prior">編集前の公開版。</param>
    /// <param name="knowledge">公開予定の資料。</param>
    /// <param name="ct">処理の中断。</param>
    /// <returns>採用済みの改善案と版。</returns>
    internal static async Task<Dictionary<string, int>> ValidatePublication(IRecords store, Publication prior, Knowledge[] knowledge, CancellationToken ct)
    {
        var versions = new Dictionary<string, int>(prior.ProposalVersions);
        await foreach (var review in store.List<ProposalReview>(Reviews, ct))
        {
            var decision = review.Decision;
            if (decision.Status is not ("採用" or "修正") || versions.GetValueOrDefault(review.Id) == review.Version ||
                knowledge.SingleOrDefault(k => k.Id == decision.TargetId) is not { } next || prior.Knowledge.Contains(next) ||
                next.Question != decision.Question || next.Answer != decision.Answer)
            {
                continue;
            }

            if (prior.Id != decision.PublicationId)
            {
                throw new PublicationConflict();
            }

            Simulate(decision, knowledge);
            versions[review.Id] = review.Version;
        }

        return versions;
    }

    /// <summary>失効・削除をその都度反映し、表示対象と母数に同じ除外規則を適用します。</summary>
    /// <param name="ct">一覧取得の中断。</param>
    /// <returns>編集者が参照できる改善案。</returns>
    internal async Task<ProposalList> List(CancellationToken ct)
    {
        var publication = await settings.Current(ct);
        if (!options.KnowledgeProposalsEnabled)
        {
            return new(false, publication.Id, []);
        }

        var active = records is CosmosRecords cosmos
            ? cosmos.Query<string>("call", new QueryDefinition("SELECT c.id AS data FROM c WHERE NOT IS_NULL(c.data.ended) AND c.data.record = true"), ct)
            : records.List<CallRecord>("call", ct).Where(c => c.Ended != null && c.Record).Select(c => c.Id);
        var ids = await active.ToHashSetAsync(StringComparer.Ordinal, ct);
        var now = clock.GetUtcNow();

        // These reads are not atomic. A source missing from the earlier call snapshot
        // may have just been created by the scanner. Filter only; TTL and the scan own cleanup.
        var sources = new List<ProposalSource>();
        await foreach (var source in records.List<ProposalSource>(Sources, ct))
        {
            if (source.Expires > now && ids.Contains(source.Id))
            {
                sources.Add(source);
            }
        }

        var decisions = await records.List<ProposalReview>(Reviews, ct).ToDictionaryAsync(r => r.Id, StringComparer.Ordinal, ct);
        var publications = new Dictionary<string, Publication>();
        var items = new List<KnowledgeProposal>();
        var facts = sources.SelectMany(s => s.Facts.Select(f => (s.Department, s.Language, Fact: f)));
        foreach (var group in facts.GroupBy(f => (f.Department, f.Language, f.Fact.Intent)))
        {
            var (department, language, intent) = group.Key;
            var id = Key(department, language, intent);
            var rows = group.Select(x => x.Fact).DistinctBy(x => x.Evidence.CallId).OrderByDescending(x => x.Evidence.At).ToArray();
            var failed = rows.Where(Unresolved).ToArray();
            var urgent = failed.Any(x => x.Urgent);
            decisions.TryGetValue(id, out var review);
            var published = publication.ProposalVersions.TryGetValue(id, out var version);
            if (failed.Length < 3 && !urgent && (review == null || (failed.Length == 0 && !published)))
            {
                continue;
            }

            var before = new List<ProposalFact>();
            var after = new List<ProposalFact>();
            var decision = review?.Decision;
            foreach (var fact in rows)
            {
                var revision = fact.Evidence.PublicationId;
                if (!publications.TryGetValue(revision, out var source))
                {
                    publications[revision] = source = await settings.Get(revision, ct);
                }

                (published && source.ProposalVersions.GetValueOrDefault(id) == version ? after : before).Add(fact);
            }

            var evidence = failed.Select(f => f.Evidence).ToArray();
            var used = evidence.SelectMany(e => e.Used).ToHashSet();
            var matches = publication.Knowledge.Where(k => used.Contains(k.Id) || ProposalAnalysis.Intent(k.Question, []) == intent)
                .Concat(SettingsService.Search(publication.Knowledge, intent.Replace("について教えてください", string.Empty, StringComparison.Ordinal)))
                .DistinctBy(k => k.Id).Take(5).ToArray();
            var kind = urgent ? "要調査" : matches.Length switch { 0 => "新規", 1 => "修正", _ => "統合" };
            var status = published && version == review?.Version ? "公開済み" : decision?.Status ?? "新規";
            items.Add(new(
                id,
                review?.Version ?? 0,
                kind,
                status,
                department,
                language,
                decision?.Question is { Length: > 0 } question ? question : intent,
                decision?.Answer ?? string.Empty,
                matches,
                failed.Length,
                rows.Length,
                evidence.FirstOrDefault()?.At ?? rows[0].Evidence.At,
                [.. rows.SelectMany(f => f.Reasons).Distinct()],
                evidence,
                Measure(before),
                Measure(after),
                urgent,
                decision?.TargetId ?? string.Empty,
                decision?.ScenarioYaml ?? string.Empty));
        }

        return new(true, publication.Id, [.. items.OrderByDescending(i => i.Urgent).ThenByDescending(i => i.Count).ThenByDescending(i => i.Last)]);
    }

    /// <summary>審査の競合と根拠を照合します。公開版は変更しません。</summary>
    /// <param name="request">編集者が明示した判定。</param>
    /// <param name="ct">審査の中断。</param>
    /// <returns>審査後の候補。</returns>
    internal async Task<KnowledgeProposal> Review(ReviewProposal request, CancellationToken ct)
    {
        var list = await List(ct);
        if (list.PublicationId != request.PublicationId || list.Items.SingleOrDefault(i => i.Id == request.Id) is not { } item ||
            item.Version != request.Version)
        {
            throw new PublicationConflict();
        }

        if (request.Status is "採用" or "修正")
        {
            Simulate(request, SettingsService.ParseKnowledge(request.DraftCsv));
        }
        else if (request.Status is "保留" or "却下")
        {
            request = request with { Question = string.Empty, Answer = string.Empty, ScenarioYaml = string.Empty, TargetId = string.Empty };
        }
        else
        {
            throw new FormatException("審査結果を確認してください。");
        }

        var current = await settings.Current(ct);
        if (current.Id != request.PublicationId)
        {
            throw new PublicationConflict();
        }

        var revision = Math.Max(item.Version, current.ProposalVersions.GetValueOrDefault(item.Id)) + 1;
        var next = new ProposalReview(item.Id, revision, clock.GetUtcNow().AddDays(30), request with { DraftCsv = string.Empty });
        await records.Update<ProposalReview>(
            Reviews,
            item.Id,
            old => (old?.Version ?? 0) == item.Version ? next : throw new PublicationConflict(),
            ct);
        return item with
        {
            Version = next.Version,
            Status = request.Status,
            Question = request.Question.Length > 0 ? request.Question : item.Question,
            Answer = request.Answer,
            TargetId = request.TargetId,
            ScenarioYaml = request.ScenarioYaml,
        };
    }

    private static bool Unresolved(ProposalFact fact) => fact.Reasons.Any(reason => reason != "有人必須");

    private static ProposalMeasure Measure(List<ProposalFact> facts) =>
        new(
            facts.Count,
            facts.Count(Unresolved),
            facts.Count(f => f.Reasons.Contains("不要転送")),
            facts.Count(f => f.Reasons.Any(s => s is "回答訂正" or "回答矛盾")),
            facts.Count(f => f.Reasons.Contains("有人必須")));

    private static void Simulate(ReviewProposal request, Knowledge[] knowledge)
    {
        if (request.ScenarioYaml.Length is 0 or > 8000 || request.Question.Length > 500 || request.Answer.Length > 4000 ||
            !knowledge.Any(k => k.Id == request.TargetId && k.Question == request.Question && k.Answer == request.Answer))
        {
            throw new FormatException("審査した ID、質問、回答と下書きを一致させ、確認用の YAML を指定してください。");
        }

        var parser = new DeserializerBuilder().WithDuplicateKeyChecking().WithNamingConvention(CamelCaseNamingConvention.Instance).Build();
        var yaml = request.ScenarioYaml.Trim();
        var inputs = yaml.StartsWith('-') || yaml.StartsWith('[')
            ? parser.Deserialize<string[]>(yaml)
            : parser.Deserialize<ScenarioScript>(yaml)?.Steps?.Select(step => step?.Say).ToArray();
        if (inputs is not { Length: > 0 and <= 20 } || inputs.Any(input => string.IsNullOrWhiteSpace(input) || input.Length > 300 ||
            !SettingsService.Search(knowledge, input).Any(k => k.Id == request.TargetId)))
        {
            throw new FormatException("各発話から対象 ID を検索できるように YAML またはナレッジを調整してください。");
        }
    }
}
