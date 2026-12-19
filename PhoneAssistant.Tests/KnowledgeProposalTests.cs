using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>個人情報を移さず、根拠を追跡したまま審査から公開までを分離できることを確認します。</summary>
public sealed class KnowledgeProposalTests
{
    /// <summary>同日実行の競合、母数、誤公開と削除時の再集計を確認します。</summary>
    /// <returns>模擬保存先での審査と公開。</returns>
    [Fact]
    public async Task OnlyReviewedChangesCanBeLinkedToPublication()
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var token = TestContext.Token;
        var options = new PhoneOptions { KnowledgeProposalsEnabled = true };
        var settings = new SettingsService(store, new SettingsTests.TestPublisher(), options);
        var calls = new Calls(store, new PhoneOptions { BlobEndpoint = "https://blob.test" });
        using var service = new KnowledgeProposals(store, settings, options, TimeProvider.System, NullLogger<KnowledgeProposals>.Instance);
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 4; i++)
        {
            var call = await calls.Start($"NTcall{i}", "anonymous", Publication.Initial, token);
            await calls.Update(
                call.Id,
                old => old with
                {
                    Ended = now,
                    Transcripts = [new("t", "caller", now, now, "山田です。駐車場は？09011112222"), new("t", "assistant", now, now, i == 3 ? "あります" : "わかりません")],
                },
                token);
        }

        Assert.Single(await Task.WhenAll(service.Scan(token), service.Scan(token)), value => value);
        var proposal = Assert.Single((await service.List(token)).Items);
        Assert.Equal(3, proposal.Count);
        Assert.Equal(4, proposal.Total);
        Assert.Equal(3, proposal.Evidence.Length);
        Assert.DoesNotContain("山田", proposal.Question);
        Assert.DoesNotContain("090", proposal.Question);
        Assert.Empty(proposal.Answer);
        const string csv = "id,category,question,answer,keywords\np,施設,駐車場はありますか,あります,駐車場";
        var review = new ReviewProposal(proposal.Id, proposal.Version, "initial", "採用", "駐車場はありますか", "あります", "p", "- 駐車場", csv);
        await Assert.ThrowsAsync<FormatException>(() => service.Review(review with { ScenarioYaml = "- 無関係" }, token));
        var result = await service.Review(review, token);
        Assert.Equal("採用", result.Status);
        Assert.Equal("initial", (await settings.Current(token)).Id);
        await Assert.ThrowsAsync<PublicationConflict>(() => service.Review(review, token));
        var intervening = await settings.Publish(Publication.Initial.Settings, "initial", token);
        var draft = Publication.Initial.Settings with { KnowledgeCsv = csv };
        await Assert.ThrowsAsync<PublicationConflict>(() => settings.Publish(draft, intervening.Id, token));
        await service.Review(review with { Version = result.Version, PublicationId = intervening.Id, ScenarioYaml = "steps:\n  - say: 駐車場" }, token);
        var next = await settings.Publish(draft, intervening.Id, token);
        var latest = await calls.Start("NTnew", "anonymous", next, token);
        await calls.Update(
            latest.Id,
            old => old with
            {
                Ended = now,
                Transcripts = [new("t", "caller", now, now, "駐車場はありますか"), new("t", "assistant", now, now, "あります")],
            },
            token);
        using var tomorrow = new KnowledgeProposals(store, settings, options, new Tomorrow(), NullLogger<KnowledgeProposals>.Instance);
        Assert.True(await tomorrow.Scan(token));
        var published = Assert.Single((await service.List(token)).Items);
        Assert.Equal("公開済み", published.Status);
        Assert.Equal(4, published.Before.Total);
        Assert.Equal(1, published.After.Total);
        Assert.Equal(0, published.After.Unresolved);
        await store.Delete("call", "NTcall0", token);
        var reduced = Assert.Single((await service.List(token)).Items);
        Assert.Equal(2, reduced.Count);
        Assert.DoesNotContain(reduced.Evidence, e => e.CallId == "NTcall0");
    }

    /// <summary>検索と回答報告は別の根拠とし、本人確認による転送は誤案内と数えません。</summary>
    /// <returns>模擬通話の照合。</returns>
    [Fact]
    public async Task EvidenceExcludesUnreportedUsageAndIneligibleCalls()
    {
        using var files = new TestFiles();
        var token = TestContext.Token;
        var calls = new Calls(files.Repository, new PhoneOptions { BlobEndpoint = "https://blob.test" });
        var call = await calls.Start("NTtest", "anonymous", Publication.Initial, token);
        Knowledge[] hits = [new("A", "a", "返金", "回答", "返金"), new("B", "b", "返金", "回答", "返金")];
        await KnowledgeProposals.RecordSearch(calls, call.Id, Publication.Initial, new("d", "s", "search_knowledge", "{}"), "返金", hits, token);
        await KnowledgeProposals.RecordUse(calls, call.Id, new("d", "u", "record_knowledge_use", "{}"), ["B", "X"], token);
        var now = DateTimeOffset.UtcNow;
        var ended = await calls.Update(
            call.Id,
            old => old with
            {
                Ended = now,
                KnowledgeIds = ["A", "B"],
                Transcripts = [new("t", "caller", now, now, "返金について"), new("t", "assistant", now, now, "本人確認が必要です")],
            },
            token);
        var fact = Assert.Single(ProposalAnalysis.Extract(ended, Publication.Initial, null, now)!.Facts);
        Assert.Equal("有人必須", Assert.Single(fact.Reasons));
        Assert.Equal("B", Assert.Single(fact.Evidence.Used));
        Assert.Equal(["A", "B"], fact.Evidence.Candidates);
        Assert.Null(ProposalAnalysis.Extract(ended with { Record = false }, Publication.Initial, null, now));
        Assert.Null(ProposalAnalysis.Extract(ended with { Id = "console-test" }, Publication.Initial, null, now));
        Assert.Null(ProposalAnalysis.Extract(ended, Publication.Initial, null, now.AddDays(31)));
    }

    /// <summary>一件の重大な誤案内でも重複せず通知し、回答文を生成しません。</summary>
    /// <returns>通知の確認。</returns>
    [Fact]
    public async Task UrgentCorrectionAlertsWithoutModelOrExternalCalls()
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var token = TestContext.Token;
        var options = new PhoneOptions { KnowledgeProposalsEnabled = true };
        var settings = new SettingsService(store, new SettingsTests.TestPublisher(), options);
        var center = await CenterSettings.Load(store, token);
        await store.Update<CenterSettings>("center", "settings", _ => center with { Features = ["notifications"] }, token);
        using var service = new KnowledgeProposals(store, settings, options, TimeProvider.System, NullLogger<KnowledgeProposals>.Instance);
        var now = DateTimeOffset.UtcNow;
        var call = new CallRecord("NTurgent", "anonymous", now, "initial", "initial")
        {
            Ended = now,
            Transcripts = [new("t", "caller", now, now, "料金はいくらですか"), new("t", "assistant", now, now, "重大な誤案内です。訂正します")],
        };
        await store.Update<CallRecord>("call", call.Id, _ => call, token);
        await service.Scan(token);
        var proposal = Assert.Single((await service.List(token)).Items);
        Assert.True(proposal.Urgent);
        Assert.Empty(proposal.Answer);
        Assert.Equal("off", Assert.Single(await store.List<NotificationRecord>("notification", token).ToArrayAsync(token)).State);
    }

    /// <summary>通話 ID の読み取り後に集計された根拠を一覧が削除しないことを確認します。</summary>
    /// <returns>集計と一覧の読み取り順を固定した回帰テスト。</returns>
    [Fact]
    public async Task ListingPreservesEvidenceGeneratedAfterCallSnapshot()
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var token = TestContext.Token;
        var options = new PhoneOptions { KnowledgeProposalsEnabled = true };
        var settings = new SettingsService(store, new SettingsTests.TestPublisher(), options);
        using var scanner = new KnowledgeProposals(store, settings, options, TimeProvider.System, NullLogger<KnowledgeProposals>.Instance);
        var now = DateTimeOffset.UtcNow;
        var call = new CallRecord("NTlate", "anonymous", now, "initial", "initial")
        {
            Ended = now,
            Transcripts = [new("t", "caller", now, now, "料金はいくらですか"), new("t", "assistant", now, now, "重大な誤案内です。訂正します")],
        };

        var interleaved = new InterleavedRecords(store, async ct =>
        {
            await store.Update<CallRecord>("call", call.Id, _ => call, ct);
            Assert.True(await scanner.Scan(ct));
            Assert.NotNull(await store.Read<ProposalSource>("proposalSource", call.Id, ct));
        });
        using var reader = new KnowledgeProposals(interleaved, settings, options, TimeProvider.System, NullLogger<KnowledgeProposals>.Instance);

        Assert.Empty((await reader.List(token)).Items);
        Assert.NotNull(await store.Read<ProposalSource>("proposalSource", call.Id, token));
        var proposal = Assert.Single((await reader.List(token)).Items);
        Assert.Equal(call.Id, Assert.Single(proposal.Evidence).CallId);
    }

    private sealed class InterleavedRecords(IRecords store, Func<CancellationToken, Task> beforeSources) : IRecords
    {
        private Func<CancellationToken, Task>? before = beforeSources;

        public Task<T?> Read<T>(string kind, string id, CancellationToken ct) => store.Read<T>(kind, id, ct);

        public Task<T> Update<T>(string kind, string id, Func<T?, T> change, CancellationToken ct)
            where T : class => store.Update(kind, id, change, ct);

        public async IAsyncEnumerable<T> List<T>(string kind, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            if (kind == "proposalSource" && Interlocked.Exchange(ref before, null) is { } run)
            {
                await run(ct);
            }

            await foreach (var row in store.List<T>(kind, ct))
            {
                yield return row;
            }
        }

        public Task<AuditEntry[]> AuditPage(string before, CancellationToken ct) => store.AuditPage(before, ct);

        public Task Delete(string kind, string id, CancellationToken ct) => store.Delete(kind, id, ct);
    }

    private sealed class Tomorrow : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddDays(1);
    }
}
