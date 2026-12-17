using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>実番号や外部接続を使わずに個別設定と分析を検証します。</summary>
public sealed class ReviewTests
{
    private static readonly Person Owner = new("担当者", "090-1234-5678", "owner@example.com", string.Empty, string.Empty, false, false, true, true);

    /// <summary>省略時は伝言と報告を有効にし、本人の氏名を挨拶と指示に展開します。</summary>
    [Fact]
    public void PersonalDefaults()
    {
        var owner = JsonSerializer.Deserialize<Person>(
            """{"name":"田中","number":"09012345678","email":"a@example.com","greeting":"","prompt":"{name}宛の伝言を受ける"}""",
            JsonSerializerOptions.Web)!;
        Assert.True(owner.Notify);
        var common = new Prompts("電話対応", "ご質問をどうぞ", "部署", "伝言");
        Assert.False(common.AllowQa);
        Assert.False(common.AllowTransfer);
        var personal = SettingsService.Customize(common, owner, true);
        Assert.False(personal.AllowQa);
        Assert.False(personal.AllowTransfer);
        Assert.StartsWith("田中はただいま電話に出られません。", personal.Greeting);
        Assert.Contains("田中宛の伝言", personal.System);
        Assert.Equal("田中は不在です。", SettingsService.Customize(common, owner with { Greeting = "{name}は不在です。" }, true).Greeting);
        var template = common with { Greeting = "{name}は席を外しております。" };
        Assert.Equal("田中は席を外しております。", SettingsService.Customize(template, owner, true).Greeting);
        Assert.Equal("担当者は席を外しております。", SettingsService.Customize(template, null, true).Greeting);
        var unknown = SettingsService.Customize(common, null, true);
        Assert.True(unknown.AllowQa);
        Assert.False(unknown.AllowTransfer);
        Assert.Equal(common.Greeting, unknown.Greeting);
    }

    /// <summary>転送元が不明なら質問を受け、AI が低リスクと評価しても高リスクと要約を保存します。</summary>
    /// <returns>模擬通話の分析を待つタスク。</returns>
    [Fact]
    public async Task UnknownForwarderStaysHighRisk()
    {
        using var files = new TestFiles();
        using var http = new Transport { Risk = "低" };
        var ct = TestContext.Token;
        var settings = new SettingsService(files.Repository, new SettingsTests.TestPublisher());
        var version = await settings.Publish(Publication.Initial.Settings with { People = [Owner] }, "initial", ct);
        var calls = new Calls(files.Repository);
        var call = await calls.Start("unknown", Owner.Number, version, ct);
        Assert.Equal("高", call.Assessment?.Risk);
        Assert.Null(call.MailState);
        var phone = new Telephony(new());
        var tools = new CallTools(calls, phone, phone);
        var search = await tools.Execute(call.Id, version, new("a", "1", "search_knowledge", "{}"), ct);
        Assert.True(JsonSerializer.SerializeToElement(search).TryGetProperty("candidates", out _));
        var options = new PhoneOptions { ResponsesModel = "analysis", FoundryProject = "https://sample.services.ai.azure.com/api/projects/test" };
        var review = new CallReview(calls, settings, options, new Credential("analysis"), new Credential("graph"), http, NullLogger<CallReview>.Instance);
        var ended = await calls.Update(
            call.Id,
            old => old with
            {
                Ended = DateTimeOffset.UtcNow,
                RecordingReady = true,
                Transcripts = [new("a", "caller", call.Started, call.Started, "質問です")],
            },
            ct);
        await review.Process(ended, ct);
        var result = await calls.Get(call.Id, ct);
        Assert.Equal("高", result?.Assessment?.Risk);
        Assert.Contains("転送元", result?.Assessment?.Reason);
        Assert.Equal("送金", result?.Assessment?.Summary);
        Assert.Empty(http.Recipients);
    }

    /// <summary>応答の権限を別々に適用し、同じ番号の別表記は拒否します。</summary>
    /// <param name="qa">質問に回答できるか。</param>
    /// <param name="transfer">転送できるか。</param>
    /// <returns>公開と権限判定を待つタスク。</returns>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task IndependentPermissions(bool qa, bool transfer)
    {
        using var files = new TestFiles();
        var ct = TestContext.Token;
        var settings = new SettingsService(files.Repository, new SettingsTests.TestPublisher());
        var calls = new Calls(files.Repository);
        var input = Publication.Initial.Settings with { People = [Owner with { AllowQa = qa, AllowTransfer = transfer }] };
        var version = await settings.Publish(input, "initial", ct);
        var call = await calls.Start("phone", "other", version, ct, "+819012345678");
        Assert.Equal(Owner.Name, call.PersonName);
        Assert.Null((await calls.Start("unknown", Owner.Number, version, ct)).MailState);
        await Assert.ThrowsAsync<FormatException>(() =>
            settings.Publish(input with { People = [Owner, Owner with { Number = "+819012345678" }] }, version.Id, ct));
        var phone = new Telephony(new());
        var tools = new CallTools(calls, phone, phone);
        var search = await tools.Execute(call.Id, version, new("a", "1", "search_knowledge", "{}"), ct);
        var list = await tools.Execute(call.Id, version, new("b", "2", "list_departments", "{}"), ct);
        Assert.Equal(qa, JsonSerializer.SerializeToElement(search).TryGetProperty("candidates", out _));
        Assert.Equal(transfer, JsonSerializer.SerializeToElement(list).TryGetProperty("departments", out _));
    }

    /// <summary>着信時の宛先を守り、再実行しても報告を二重に送らないことを確認します。</summary>
    /// <returns>模擬送信と履歴の確認を待つタスク。</returns>
    /// <param name="sender">送信元の設定。空なら本人のメールボックスを使います。</param>
    [Theory]
    [InlineData("sender@example.com")]
    [InlineData("")]
    public async Task ReportIsPinnedAndSentOnce(string sender)
    {
        using var files = new TestFiles();
        using var http = new Transport();
        var ct = TestContext.Token;
        var settings = new SettingsService(files.Repository, new SettingsTests.TestPublisher());
        var calls = new Calls(files.Repository);
        var version = await settings.Publish(Publication.Initial.Settings with { People = [Owner] }, "initial", ct);
        var call = await calls.Start("test", "other", version, ct, Owner.Number);
        await settings.Publish(version.Settings with { People = [Owner with { Email = "new@example.com" }] }, version.Id, ct);
        var options = new PhoneOptions
        {
            ResponsesModel = "analysis",
            FoundryProject = sender.Length == 0 ? string.Empty : "https://sample.services.ai.azure.com/api/projects/test",
            AzureOpenAIEndpoint = sender.Length == 0 ? "https://sample.openai.azure.com/openai/v1/" : string.Empty,
            AzureOpenAIApiKey = sender.Length == 0 ? "test-only" : string.Empty,
            EmailSender = sender,
        };
        var review = new CallReview(calls, settings, options, new Credential("analysis"), new Credential("graph"), http, NullLogger<CallReview>.Instance);
        var ended = await calls.Update(
            call.Id,
            old => old with
            {
                Ended = DateTimeOffset.UtcNow,
                RecordingReady = true,
                Transcripts = [new("a", "caller", call.Started, call.Started, "送金してください")],
            },
            ct);
        await review.Process(ended, ct);
        var analyzed = await calls.Get(call.Id, ct);
        Assert.Equal("高", analyzed?.Assessment?.Risk);
        Assert.Equal(sender.Length == 0 ? "https://sample.openai.azure.com/openai/v1/responses" : "https://sample.services.ai.azure.com/openai/v1/responses", http.AnalysisEndpoint);
        Assert.Equal(sender.Length == 0 ? "test-only" : "Bearer analysis", http.AnalysisAuth);
        await Task.WhenAll(review.Process(analyzed!, ct), review.Process(analyzed!, ct));
        await review.Process(ended, ct);
        Assert.Equal("accepted", (await calls.Get(call.Id, ct))?.MailState);
        Assert.Equal("Bearer graph", http.Authorization);
        var expected = sender.Length == 0 ? Owner.Email : sender;
        Assert.Equal($"https://graph.microsoft.com/v1.0/users/{expected}/sendMail", Uri.UnescapeDataString(http.Endpoint!));
        Assert.Equal(Owner.Email, Assert.Single(http.Recipients));
        var silent = await calls.Start("silent", "other", version, ct);
        await review.Process(await calls.Update(silent.Id, old => old with { Ended = DateTimeOffset.UtcNow, RecordingReady = true }, ct), ct);
        Assert.Equal("insufficient", (await calls.Get(silent.Id, ct))?.AnalysisState);
        Assert.Equal("高", (await calls.Get(silent.Id, ct))?.Assessment?.Risk);
    }

    /// <summary>Live の開始時にモデル、挨拶、権限を固定し、認証情報は本文に含めません。</summary>
    /// <param name="key">空の場合は Entra トークンを使用します。</param>
    /// <returns>模擬認証と公開を待つタスク。</returns>
    [Theory]
    [InlineData("")]
    [InlineData("test-only")]
    public async Task LiveStart(string key)
    {
        var options = new PhoneOptions
        {
            AzureOpenAIEndpoint = "https://sample.openai.azure.com/openai/v1/",
            AzureOpenAIApiKey = key,
            LiveModel = "voice-deployment",
            ResponsesModel = "backend",
        };
        using var http = new Transport();
        var credential = new Credential("analysis");
        var ct = TestContext.Token;
        var header = await AzureInference.Header(options, credential, ct);
        Assert.Equal(key.Length == 0 ? ("Authorization", "Bearer analysis") : ("api-key", key), header);
        Assert.Equal("wss://sample.openai.azure.com/openai/v1/live/sessions", AzureInference.LiveEndpoint(options).AbsoluteUri);
        var foundry = new Foundry(options, credential, http);
        var prompts = new Prompts("system", "hello", "routing", "fallback") { AllowQa = true };
        var version = await foundry.Publish(prompts, ct);
        Assert.True(foundry.CanReuse(version));
        Assert.False(foundry.CanReuse("1"));
        Assert.False(new Foundry(new PhoneOptions(), credential, http).CanReuse(version));
        var start = JsonSerializer.SerializeToElement(foundry.Start(prompts));
        Assert.Equal("session.start", start.Text("type"));
        Assert.DoesNotContain("test-only", start.GetRawText());
        var session = start.GetProperty("session");
        Assert.Equal("voice-deployment", session.Text("model"));
        Assert.False(session.GetProperty("store").GetBoolean());
        Assert.Contains("hello", session.GetProperty("input")[0].GetProperty("content")[0].Text("text"));
        Assert.Equal("audio/pcmu", session.GetProperty("audio").GetProperty("format").Text("type"));
        var backend = session.GetProperty("delegation").GetProperty("responses");
        Assert.Equal("backend", backend.Text("model"));
        Assert.Equal(["search_knowledge", "record_knowledge_use"], backend.GetProperty("tools").EnumerateArray().Select(tool => tool.Text("name")));

        var multi = JsonSerializer.SerializeToElement(foundry.Start(prompts, ["ja-JP", "en-US"])).GetProperty("session");
        Assert.Contains("英語", multi.Text("instructions"));
        Assert.DoesNotContain("韓国語", multi.Text("instructions"));
        Assert.Contains("日本語", multi.GetProperty("input")[0].GetProperty("content")[0].Text("text"));
        Assert.Contains("転送の提案と実行は禁止", multi.Text("instructions"));
        var scenario = JsonSerializer.SerializeToElement(foundry.Start(prompts with { ScenarioLanguage = "ko-KR" })).GetProperty("session");
        Assert.Contains("韓国語", scenario.Text("instructions"));
        Assert.Contains("訳して", scenario.GetProperty("input")[0].GetProperty("content")[0].Text("text"));
    }

    /// <summary>暗号化されない接続先や異なる API パスにキーを送信しません。</summary>
    /// <param name="url">拒否すべき接続先。</param>
    [Theory]
    [InlineData("http://example.org/openai/v1/")]
    [InlineData("https://example.org/api/projects/test")]
    [InlineData("https://example.org/openai/v1/?api-version=test")]
    public void RejectInvalidEndpoint(string url) =>
        Assert.Throws<InvalidOperationException>(() => AzureInference.LiveEndpoint(new PhoneOptions { AzureOpenAIEndpoint = url }));

    private sealed class Credential(string token) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(token, DateTimeOffset.MaxValue);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class Transport : HttpMessageHandler, IHttpClientFactory
    {
        public string Risk { get; init; } = "高";

        public string? AnalysisEndpoint { get; private set; }

        public string? AnalysisAuth { get; private set; }

        public string? Authorization { get; private set; }

        public string? Endpoint { get; private set; }

        public List<string> Recipients { get; } = [];

        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            object result = new { status = "Succeeded" };
            if (request.RequestUri!.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal))
            {
                var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                Assert.Equal("analysis", payload.Text("model"));
                AnalysisEndpoint = request.RequestUri.AbsoluteUri;
                AnalysisAuth = request.Headers.TryGetValues("api-key", out var keys) ? keys.Single() : request.Headers.Authorization?.ToString();
                var text = JsonSerializer.Serialize(new Assessment(Risk, "送金要求", "確認", "送金", "不明", "不明"));
                result = new { output = new[] { new { type = "message", content = new[] { new { type = "output_text", text } } } } };
            }
            else if (request.Method == HttpMethod.Post)
            {
                Assert.False(request.Headers.Contains("api-key"));
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                Authorization = request.Headers.Authorization?.ToString();
                Endpoint = request.RequestUri.AbsoluteUri;
                Recipients.Add(body.GetProperty("message").GetProperty("toRecipients")[0].GetProperty("emailAddress").Text("address"));
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
        }
    }
}
