using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>
/// 管理者が公開する YAML、CSV、受付時間を検証します。誤った設定が現在の応対方針を置き換えないことも確認します。
/// </summary>
public sealed class SettingsTests
{
    /// <summary>電話転送先を公開時に統一し、再取得後も発信に使える形式を保ちます。</summary>
    /// <returns>公開と再取得を確認するタスク。</returns>
    [Fact]
    public async Task DepartmentNumbersAreNormalizedBeforePublication()
    {
        using var files = new TestFiles();
        var service = new SettingsService(files.Repository, new TestPublisher());
        var ct = TestContext.Token;
        var input = Publication.Initial.Settings with
        {
            Departments =
            [
                new("a", "営業", "営業", [], "03-1234-5678", true),
                new("b", "受付", "受付", [], "090 (1234) 5678", true),
                new("c", "海外", "海外", [], "+1 202-555-0123", true),
                new("d", "国内", "国内", [], "815012345678", true),
                new("e", "受電", "受電", [], string.Empty, true, true),
            ],
        };
        var invalid = input with { Departments = [input.Departments[0] with { Number = "03-123" }] };
        await Assert.ThrowsAsync<FormatException>(() => service.Publish(invalid, "initial", ct));
        var published = await service.Publish(input, "initial", ct);
        Assert.Equal("+81312345678", published.Settings.Departments[0].Number);
        var saved = await service.Current(ct);
        Assert.Equal(["+81312345678", "+819012345678", "+12025550123", "+815012345678", string.Empty], saved.Settings.Departments.Select(d => d.Number));
        var phone = new Telephony(new PhoneOptions { TwilioNumber = "03-1234-5678", TwilioAccountSid = "account" });
        Assert.True(phone.Accepts("account", "+81312345678"));
        Assert.False(phone.Accepts("account", "+81312345679"));
        Assert.False(phone.Accepts("other", "+81312345678"));
    }

    /// <summary>
    /// 項目不足、重複、形式違いを含むプロンプトを公開できないことを確認します。
    /// </summary>
    /// <param name="yaml">管理画面から送られる不正な YAML の例。</param>
    [Theory]
    [InlineData("bad")]
    [InlineData("system: s\nrouting: r\nfallback: f")]
    [InlineData("system: s\nsystem: t\ngreeting: g\nrouting: r\nfallback: f")]
    [InlineData("system: [one, two]\ngreeting: g\nrouting: r\nfallback: f")]
    public void InvalidPromptsAreRejected(string yaml) => Assert.ThrowsAny<Exception>(() => SettingsService.ParsePrompts(yaml));

    /// <summary>
    /// 見出し不足や ID の重複がある CSV を公開できないことを確認します。運用履歴で回答の根拠を一意にたどるための検証です。
    /// </summary>
    /// <param name="csv">公開前に検証する不正な CSV の例。</param>
    [Theory]
    [InlineData("id,category,question,answer\n1,請求,質問,回答")]
    [InlineData("id,category,question,answer,keywords\n1,請求,質問,回答,例\n1,請求,質問,回答,例")]
    [InlineData("id,category,question,answer,keywords\n1,請求,質問,\"閉じていない,例")]
    [InlineData("id,category,question,answer,keywords\n,請求,質問,回答,例")]
    public void InvalidKnowledgeIsRejected(string csv) => Assert.ThrowsAny<Exception>(() => SettingsService.ParseKnowledge(csv));

    /// <summary>
    /// 引用符付きのセル内改行が残り、日本語の幅や字種が違っても関連する回答を検索できることを確認します。
    /// </summary>
    /// <param name="query">表記やカテゴリの照合を確認する検索文。</param>
    /// <param name="found">その検索文から回答候補が得られるべきかどうか。</param>
    [Theory]
    [InlineData("ｸﾚｼﾞｯﾄｶｰﾄﾞ", true)]
    [InlineData("くれじっとかーどで支払えますか", true)]
    [InlineData("支払い", true)]
    [InlineData("アカウント削除", false)]
    [InlineData(" ", false)]
    public void CsvQuotesMultilineAndJapaneseSearch(string query, bool found)
    {
        var entries = SettingsService.ParseKnowledge("\uFEFFid,category,question,answer,keywords\r\nA,支払い,カードで支払えますか,\"はい、\"\"カード\"\"です。\r\n翌日反映されます。\",クレジットカード\r\n");
        Assert.Contains("\"カード\"です。\r\n翌日", Assert.Single(entries).Answer);
        Assert.Equal(found, SettingsService.Search(entries, query).Length > 0);
    }

    /// <summary>
    /// 深夜営業は前日の営業開始に続く時間帯として扱われ、単純な曜日の一致だけで判定しないことを確認します。
    /// </summary>
    /// <param name="utc">日本時間へ変換して受電可否を調べる着信時刻。</param>
    /// <param name="expected">その時刻に受電できるかの期待値。</param>
    [Theory]
    [InlineData("2026-12-06T16:00:00+00:00", true)]
    [InlineData("2026-12-07T08:00:00+00:00", false)]
    [InlineData("2026-12-07T16:00:00+00:00", true)]
    [InlineData("2026-12-07T18:00:00+00:00", false)]
    public void OvernightHoursFollowTheOpeningDay(string utc, bool expected)
    {
        var hours = new OfficeHours([0, 1], new(23, 0), new(2, 0), "Asia/Tokyo");
        Assert.Equal(expected, SettingsService.IsOpen(hours, DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// AzureLive の公開に失敗したときと、編集が競合したときに、最後に確認済みの版が通話から参照できることを確認します。
    /// </summary>
    /// <returns>障害時に公開済みの設定を維持することを検証するテストのタスク。</returns>
    [Fact]
    public async Task PublicationFailureAndStaleUpdatesKeepLastPublishedVersion()
    {
        using var files = new TestFiles();
        var publisher = new TestPublisher();
        var service = new SettingsService(files.Repository, publisher);
        var input = Publication.Initial.Settings;
        var first = await service.Publish(input, "initial", TestContext.Token);
        publisher.Fail = true;
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.Publish(input with { PromptsYaml = input.PromptsYaml.Replace("丁寧", "簡潔") }, first.Id, TestContext.Token));
        Assert.Equal(first.Id, (await service.Current(TestContext.Token)).Id);
        await Assert.ThrowsAsync<PublicationConflict>(() => service.Publish(input, "initial", TestContext.Token));
        publisher.Fail = false;
        var second = await service.Publish(input with { KnowledgeCsv = input.KnowledgeCsv + "a,部署,質問,回答,用件\n" }, first.Id, TestContext.Token);
        Assert.Equal(first.AgentVersion, second.AgentVersion);
        Assert.NotEqual(first.KnowledgeVersion, second.KnowledgeVersion);
        var ct = TestContext.Token;
        var stored = await files.Repository.Read<Publication>("publication", second.Id, ct);
        Assert.NotNull(stored);
        Assert.Empty(stored.Knowledge);
        Assert.Empty(stored.Settings.KnowledgeCsv);
        Assert.Equal(second.Settings.KnowledgeCsv, await files.Repository.Read<string>("knowledge", second.KnowledgeVersion, ct));
        Assert.Equal(first.Settings.KnowledgeCsv, (await service.Get(first.Id, ct)).Settings.KnowledgeCsv);
        var third = await service.Publish(second.Settings with { Notice = "案内を変更" }, second.Id, ct);
        Assert.Equal(second.KnowledgeVersion, third.KnowledgeVersion);
        Assert.Equal(second.Knowledge, (await service.Current(ct)).Knowledge);
        await files.Repository.Delete("knowledge", second.KnowledgeVersion, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.Current(ct));
    }

    /// <summary>
    /// 同じ公開版を読み取った二つの編集が同時に進んでも、公開先の参照を更新できるのは片方だけであることを確認します。
    /// </summary>
    /// <returns>公開の競合と確定した設定を検証するタスク。</returns>
    [Fact]
    public async Task ConcurrentPublicationOfTheSameVersionAllowsExactlyOneWinner()
    {
        using var files = new TestFiles();
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = time.Token;
        var publisher = new ConcurrentPublisher();
        var service = new SettingsService(files.Repository, publisher);
        var settings = Publication.Initial.Settings;
        var one = PublishOrConflict(settings with { Notice = "第一案" });
        var two = PublishOrConflict(settings with { Notice = "第二案" });
        var winner = Assert.Single((await Task.WhenAll(one, two)).OfType<Publication>());
        var current = await service.Current(ct);
        Assert.Equal(winner.Id, current.Id);
        Assert.Equal(winner.Settings.Notice, current.Settings.Notice);

        async Task<Publication?> PublishOrConflict(SettingsInput candidate)
        {
            try
            {
                return await service.Publish(candidate, "initial", ct);
            }
            catch (PublicationConflict)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 外部サービスへ接続せず、版の公開が成功する場合と失敗する場合を再現します。
    /// </summary>
    internal sealed class TestPublisher : IAgentPublisher
    {
        /// <summary>
        /// Gets or sets a value indicating whether the test publisher should reject the request.
        /// </summary>
        /// <remarks>
        /// 一時的な通信障害を想定し、公開済みの設定が残ることを確かめるときに使います。
        /// </remarks>
        public bool Fail { get; set; }

        /// <inheritdoc/>
        public Task<string> Publish(Prompts prompts, CancellationToken ct) => Fail
            ? Task.FromException<string>(new HttpRequestException("Test failure"))
            : Task.FromResult("1");
    }

    private sealed class ConcurrentPublisher : IAgentPublisher
    {
        private readonly TaskCompletionSource bothEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int count;

        public async Task<string> Publish(Prompts prompts, CancellationToken ct)
        {
            var request = Interlocked.Increment(ref count);
            if (request == 2)
            {
                bothEntered.SetResult();
            }

            await bothEntered.Task.WaitAsync(ct);
            return request.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
