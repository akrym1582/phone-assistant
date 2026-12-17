using System.Net.Http.Json;
using System.Text.Json;
using Azure.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>AI が返した採点や依頼事項の採用条件を外部接続なしで検証します。</summary>
public sealed class InsightTests
{
    /// <summary>対象外項目は分母から除外し、採点不足や範囲外は集計しません。</summary>
    [Fact]
    public void QualityExcludesUnavailableCategories()
    {
        Assert.Equal(100, InsightsWorker.Score([10, 15, 20, 15, 20, 15, 5]));
        Assert.Equal(50, InsightsWorker.Score([null, null, 10, null, 10, null, null]));
        Assert.Null(InsightsWorker.Score([null, null, null, null, null, null, null]));
        Assert.Null(InsightsWorker.Score([11, 12, 5, 0, 9, 1, 0]));
        Assert.Null(InsightsWorker.Score([10]));
    }

    /// <summary>引用が実際の発話に存在する依頼だけを採用します。</summary>
    [Fact]
    public void CommitmentsMustQuoteCall()
    {
        var now = DateTimeOffset.UtcNow;
        Transcript[] lines = [new("a", "caller", now, now, "明日折り返してください")];
        var task = new Commitment("callback", "折り返し", "明日折り返し", null);
        Assert.True(InsightsWorker.Grounded(task, lines));
        Assert.False(InsightsWorker.Grounded(task with { Quote = "明日17時" }, lines));
        Assert.False(InsightsWorker.Grounded(task with { Kind = "transfer" }, lines));
        Assert.NotEqual(InsightsWorker.Fingerprint(lines), InsightsWorker.Fingerprint([]));
    }

    /// <summary>模擬 Responses が返した約束を保存し、再分析で同じ案件を増やしません。</summary>
    /// <returns>永続化された分析と案件の照合を待つタスク。</returns>
    [Fact]
    public async Task ReanalysisDoesNotDuplicateCallbacks()
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var ct = TestContext.Token;
        var config = (await CenterSettings.Load(store, ct)) with { Features = ["cases", "risk", "callback", "emotion", "quality", "faq", "languages"] };
        var calls = new Calls(store);
        var call = await calls.Start("test", "+81300000000", Publication.Initial, ct);
        var now = DateTimeOffset.UtcNow;
        await calls.Update(
            call.Id,
            old => old with
            {
                Ended = now,
                Transcripts = [new("t", "caller", now, now, "折り返し希望"), new("t", "assistant", now, now, "承知しました")],
            },
            ct);
        var settings = new SettingsService(store, new SettingsTests.TestPublisher());
        var options = new PhoneOptions { ResponsesModel = "analysis", AzureOpenAIEndpoint = "https://example.test/openai/v1/", AzureOpenAIApiKey = "dummy" };
        using var mock = new ResponseHandler();
        using var worker = new InsightsWorker(store, settings, new CaseService(store), options, new ManagedIdentityCredential(), mock, NullLogger<InsightsWorker>.Instance);
        await worker.Scan(config, ct);
        var row = await store.Read<CallInsights>("insight", call.Id, ct);
        Assert.NotNull(row);
        Assert.Equal("低", row.Risk);
        Assert.Equal("平静", row.Emotion);
        Assert.Equal("営業時間", Assert.Single(row.Gaps));
        Assert.Equal(80, Assert.Single(row.Quality).Score);
        Assert.Single(row.Tasks);
        await store.Update<InsightJob>("insightJob", call.Id, _ => new(call.Id, now, 0, true), ct);
        await worker.Scan(config, ct);
        Assert.Single(await store.List<CaseRecord>("case", ct).ToArrayAsync(ct));
    }

    /// <summary>終話分析の後に届く高リスク判定とその根拠を再推論なしで反映します。</summary>
    /// <returns>通話評価前後の走査を待つタスク。</returns>
    [Fact]
    public async Task LateAssessmentUpdatesCachedRisk()
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var ct = TestContext.Token;
        var config = (await CenterSettings.Load(store, ct)) with { Features = ["risk"] };
        var calls = new Calls(store);
        var call = await calls.Start("test", "+81300000000", Publication.Initial, ct);
        var now = DateTimeOffset.UtcNow;
        await calls.Update(
            call.Id,
            old => old with
            {
                PersonName = "担当者",
                Assessment = null,
                Ended = now,
                Transcripts = [new("t", "caller", now, now, "確認希望")],
            },
            ct);
        var settings = new SettingsService(store, new SettingsTests.TestPublisher());
        var options = new PhoneOptions { ResponsesModel = "analysis", AzureOpenAIEndpoint = "https://example.test/openai/v1/", AzureOpenAIApiKey = "dummy" };
        using var mock = new ResponseHandler();
        using var worker = new InsightsWorker(store, settings, new CaseService(store), options, new ManagedIdentityCredential(), mock, NullLogger<InsightsWorker>.Instance);
        await worker.Scan(config, ct);
        Assert.Equal("低", (await store.Read<CallInsights>("insight", call.Id, ct))?.Risk);
        await calls.Update(call.Id, old => old with { Assessment = new("高", "機密要求", string.Empty, string.Empty, string.Empty, string.Empty) }, ct);
        await worker.Scan(config, ct);
        var row = await store.Read<CallInsights>("insight", call.Id, ct);
        Assert.Equal("高", row?.Risk);
        Assert.Equal("機密要求", row?.Reason);
        Assert.Equal(1, mock.Requests);
    }

    /// <summary>感情単独でもライブ分析し、テスト用の通話は終了後に残しません。</summary>
    /// <returns>模擬通話の分析と一覧の照合を待つタスク。</returns>
    [Fact]
    public async Task LiveEmotionTracksChangesAndKeepsConsoleInMemory()
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var ct = TestContext.Token;
        var config = (await CenterSettings.Load(store, ct)) with { Features = ["emotion"] };
        var calls = new Calls(store);
        var call = await calls.Start("test", "anonymous", Publication.Initial, ct);
        var now = DateTimeOffset.UtcNow.AddSeconds(-3);
        await calls.Update(call.Id, old => old with { PersonName = "担当", Transcripts = [new("t", "caller", now, now, "確認希望")] }, ct);
        using var session = calls.BeginConsole(Publication.Initial);
        session.Connected();
        session.Transcript(JsonSerializer.SerializeToElement(new { type = "session.input_transcript.delta", delta = "確認希望", start_ms = -3000, end_ms = -2000 }));
        var settings = new SettingsService(store, new SettingsTests.TestPublisher());
        var options = new PhoneOptions { ResponsesModel = "analysis", AzureOpenAIEndpoint = "https://example.test/openai/v1/", AzureOpenAIApiKey = "dummy" };
        using var mock = new ResponseHandler();
        using var worker = new InsightsWorker(store, settings, new CaseService(store), options, new ManagedIdentityCredential(), mock, NullLogger<InsightsWorker>.Instance, calls);
        await worker.Scan(config, ct);
        var controller = new Controllers.InsightsController(store);
        var rows = await controller.Live(calls, ct);
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal("確認の依頼", row.EmotionReason));
        Assert.Null(await store.Read<CallInsights>("insight", session.Current.Id, ct));
        session.Dispose();
        await store.Update<CallInsights>("insight", call.Id, old => old! with { Emotion = "不安", Updated = now.AddMinutes(-1) }, ct);
        await calls.Update(call.Id, old => old with { Transcripts = [new("t", "caller", now, now, "改めて確認希望")] }, ct);
        await worker.Scan(config, ct);
        var updated = Assert.Single(await controller.Live(calls, ct));
        Assert.Equal("不安", updated.PreviousEmotion);
        Assert.Equal("平静", updated.Emotion);
        await calls.Update(call.Id, old => old with { Ended = DateTimeOffset.UtcNow }, ct);
        Assert.Empty(await controller.Live(calls, ct));
    }

    private sealed class ResponseHandler : HttpMessageHandler, IHttpClientFactory
    {
        internal int Requests { get; private set; }

        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            const string text = """
                {"risk":"低","emotion":"平静","emotionReason":"確認の依頼","gaps":["営業時間"],"language":"日本語",
                 "tasks":[{"kind":"callback","title":"折り返す","quote":"折り返し希望"},{"kind":"callback","quote":"偽の発言","title":"無効"}],
                 "quality":[{"speaker":"assistant","points":[8,null,null,null,null,null,null],"feedback":"挨拶を確認"}]}
                """;
            var output = new[] { new { type = "message", content = new[] { new { type = "output_text", text } } } };
            return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new { output }) });
        }
    }
}
