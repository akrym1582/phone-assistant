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
        var settings = Publication.Initial.Settings with { People = [owner] };
        var rules = settings.Resolve(owner.Number).Rules;
        var fallback = settings.Resolve(null).Rules;
        Assert.True(fallback.Notify);
        Assert.Empty(fallback.Email);
        var disabled = settings with { UnknownForwarder = new(true, false, false, "desk@example.com") };
        Assert.False(disabled.Resolve(null).Rules.Notify);
        var personal = SettingsService.Customize(common, owner, rules);
        Assert.False(personal.AllowQa);
        Assert.False(personal.AllowTransfer);
        Assert.StartsWith("田中はただいま電話に出られません。", personal.Greeting);
        Assert.Contains("田中宛の伝言", personal.System);
        Assert.Equal("田中は不在です。", SettingsService.Customize(common, owner with { Greeting = "{name}は不在です。" }, rules).Greeting);
        var template = common with { Greeting = "{name}は席を外しております。" };
        Assert.Equal("田中は席を外しております。", SettingsService.Customize(template, owner, rules).Greeting);
        Assert.Equal("担当者は席を外しております。", SettingsService.Customize(template, null, fallback).Greeting);
        var unknown = SettingsService.Customize(common, null, fallback);
        Assert.True(unknown.AllowQa);
        Assert.False(unknown.AllowTransfer);
        Assert.Equal(common.Greeting, unknown.Greeting);
    }

    /// <summary>転送元が不明でも質問を受け、会話の評価と要約を保存します。</summary>
    /// <param name="risk">模擬分析が返す会話のリスク。</param>
    /// <returns>模擬通話の分析を待つタスク。</returns>
    [Theory]
    [InlineData("低")]
    [InlineData("中")]
    [InlineData("高")]
    public async Task UnknownForwarderUsesConversationRisk(string risk)
    {
        using var files = new TestFiles();
        using var http = new Transport { Risk = risk };
        var ct = TestContext.Token;
        var settings = new SettingsService(files.Repository, new SettingsTests.TestPublisher());
        var version = await settings.Publish(Publication.Initial.Settings with { People = [Owner] }, "initial", ct);
        var calls = new Calls(files.Repository);
        var call = await calls.Start("unknown", Owner.Number, version, ct);
        Assert.Null(call.Assessment);
        Assert.Null(call.MailState);
        var phone = new Telephony(new());
        var tools = new CallTools(calls, new(phone, phone));
        var search = await tools.Execute(call.Id, version, new("a", "1", "search_knowledge", "{}"), ct);
        Assert.True(JsonSerializer.SerializeToElement(search).TryGetProperty("candidates", out _));
        var options = new PhoneOptions { ResponsesModel = "analysis", AzureOpenAIEndpoint = "https://sample.openai.azure.com/openai/v1/" };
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
        Assert.Equal(risk, result?.Assessment?.Risk);
        Assert.Equal("送金要求", result?.Assessment?.Reason);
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
        var tools = new CallTools(calls, new(phone, phone));
        var search = await tools.Execute(call.Id, version, new("a", "1", "search_knowledge", "{}"), ct);
        var list = await tools.Execute(call.Id, version, new("b", "2", "list_departments", "{}"), ct);
        Assert.Equal(qa, JsonSerializer.SerializeToElement(search).TryGetProperty("candidates", out _));
        Assert.Equal(transfer, JsonSerializer.SerializeToElement(list).TryGetProperty("departments", out _));
    }

    /// <summary>未通知、未登録、無効な転送元では共通の許可と着信時の報告先を適用します。</summary>
    /// <param name="number">回線から届いた転送元。</param>
    /// <param name="registered">個人設定を登録するかどうか。</param>
    /// <returns>関数の許可判定と模擬メールの確認を待つタスク。</returns>
    [Theory]
    [InlineData(null, false)]
    [InlineData("0312345678", true)]
    [InlineData("09012345678", true)]
    public async Task UnknownRulesArePinned(string? number, bool registered)
    {
        using var files = new TestFiles();
        using var http = new Transport();
        var ct = TestContext.Token;
        var settings = new SettingsService(files.Repository, new SettingsTests.TestPublisher());
        var calls = new Calls(files.Repository);
        var input = Publication.Initial.Settings with
        {
            People = registered ? [Owner with { Enabled = false }] : [],
            UnknownForwarder = new(false, true, true, "desk@example.com"),
        };
        var version = await settings.Publish(input, "initial", ct);
        var call = await calls.Start("unknown", Owner.Number, version, ct, number);
        Assert.Null(call.PersonName);
        Assert.Equal("pending", call.MailState);
        var (person, rules) = version.Settings.Resolve(call.ForwardedFrom);
        var prompts = SettingsService.Customize(SettingsService.ParsePrompts(input.PromptsYaml), person, rules);
        Assert.False(prompts.AllowQa);
        Assert.True(prompts.AllowTransfer);
        Assert.DoesNotContain("desk@example.com", prompts.System);
        var phone = new Telephony(new());
        var tools = new CallTools(calls, new(phone, phone));
        var search = await tools.Execute(call.Id, version, new("a", "1", "search_knowledge", "{}"), ct);
        var list = await tools.Execute(call.Id, version, new("b", "2", "list_departments", "{}"), ct);
        Assert.True(JsonSerializer.SerializeToElement(search).TryGetProperty("error", out _));
        Assert.True(JsonSerializer.SerializeToElement(list).TryGetProperty("departments", out _));

        await settings.Publish(input with { UnknownForwarder = new(true, false, true, "new@example.com") }, version.Id, ct);
        var review = new CallReview(calls, settings, new(), new Credential("analysis"), new Credential("graph"), http, NullLogger<CallReview>.Instance);
        var ended = await calls.Update(call.Id, old => old with { Ended = DateTimeOffset.UtcNow, RecordingReady = true }, ct);
        await review.Process(ended, ct);
        await review.Process((await calls.Get(call.Id, ct))!, ct);
        Assert.Equal("desk@example.com", Assert.Single(http.Recipients));
    }

    /// <summary>報告が既定でオンでも宛先が空なら設定を公開でき、送信を予約しません。</summary>
    /// <returns>公開と着信履歴の確認を待つタスク。</returns>
    [Fact]
    public async Task UnknownForwarderWithoutMailboxSkipsMail()
    {
        using var files = new TestFiles();
        var ct = TestContext.Token;
        var settings = new SettingsService(files.Repository, new SettingsTests.TestPublisher());
        var fallback = JsonSerializer.Deserialize<ForwardingRules>(
            """{"allowQa":true,"allowTransfer":false}""", JsonSerializerOptions.Web)!;
        Assert.True(fallback.Notify);
        Assert.Empty(fallback.Email);
        var input = Publication.Initial.Settings with { UnknownForwarder = fallback with { Email = "   " } };
        var version = await settings.Publish(input, "initial", ct);
        Assert.True(version.Settings.UnknownForwarder!.Notify);
        Assert.Empty(version.Settings.UnknownForwarder.Email);
        var call = await new Calls(files.Repository).Start("unknown", "anonymous", version, ct);
        Assert.Null(call.MailState);
        Assert.Equal("pending", call.AnalysisState);
    }

    /// <summary>不明時の報告先を検証し、有効な本人の転送・報告禁止を優先します。</summary>
    /// <returns>公開と着信履歴の確認を待つタスク。</returns>
    [Fact]
    public async Task PersonalRulesOverrideUnknownRules()
    {
        using var files = new TestFiles();
        var ct = TestContext.Token;
        var settings = new SettingsService(files.Repository, new SettingsTests.TestPublisher());
        var input = Publication.Initial.Settings with { People = [Owner with { AllowQa = true, Notify = false }] };
        foreach (var email in new[] { "invalid", "one@example.com,two@example.com" })
        {
            await Assert.ThrowsAsync<FormatException>(() => settings.Publish(input with { UnknownForwarder = new(false, true, true, email) }, "initial", ct));
        }

        var version = await settings.Publish(input with { UnknownForwarder = new(false, true, true, "desk@example.com") }, "initial", ct);
        var call = await new Calls(files.Repository).Start("known", "anonymous", version, ct, Owner.Number);
        Assert.Equal(Owner.Name, call.PersonName);
        Assert.Null(call.MailState);
        var rules = version.Settings.Resolve(call.ForwardedFrom).Rules;
        Assert.True(rules.AllowQa);
        Assert.False(rules.AllowTransfer);
        Assert.False(rules.Notify);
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
            AzureOpenAIEndpoint = "https://sample.openai.azure.com/openai/v1/",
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
        Assert.Equal("https://sample.openai.azure.com/openai/v1/responses", http.AnalysisEndpoint);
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
        Assert.Null((await calls.Get(silent.Id, ct))?.Assessment);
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
        var credential = new Credential("analysis");
        var ct = TestContext.Token;
        var header = await AzureInference.Header(options, credential, ct);
        Assert.Equal(key.Length == 0 ? ("Authorization", "Bearer analysis") : ("api-key", key), header);
        Assert.Equal("wss://sample.openai.azure.com/openai/v1/live/sessions", AzureInference.LiveEndpoint(options).AbsoluteUri);
        var liveConnection = new AzureLive(options, credential);
        var prompts = new Prompts("system", "hello", "routing", "fallback") { AllowQa = true };
        var version = await liveConnection.Publish(prompts, ct);
        Assert.True(liveConnection.CanReuse(version));
        Assert.False(liveConnection.CanReuse("1"));
        Assert.False(new AzureLive(new PhoneOptions(), credential).CanReuse(version));
        var start = JsonSerializer.SerializeToElement(liveConnection.Start(prompts));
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

        var multi = JsonSerializer.SerializeToElement(liveConnection.Start(prompts, ["ja-JP", "en-US"])).GetProperty("session");
        Assert.Contains("英語", multi.Text("instructions"));
        Assert.DoesNotContain("韓国語", multi.Text("instructions"));
        Assert.Contains("日本語", multi.GetProperty("input")[0].GetProperty("content")[0].Text("text"));
        Assert.Contains("転送の提案と実行は禁止", multi.Text("instructions"));
        var scenario = JsonSerializer.SerializeToElement(liveConnection.Start(prompts with { ScenarioLanguage = "ko-KR" })).GetProperty("session");
        Assert.Contains("韓国語", scenario.Text("instructions"));
        Assert.Contains("訳して", scenario.GetProperty("input")[0].GetProperty("content")[0].Text("text"));
    }

    /// <summary>古い分析とメール送信の各応答が遅れても、更新後の録音だけを評価し通知は一度に限ります。</summary>
    /// <returns>模擬応答の間に録音が更新された履歴の検証。</returns>
    [Fact]
    public async Task LateRecordingInvalidatesReviewAndKeepsMailReceipt()
    {
        using var files = new TestFiles();
        var ct = TestContext.Token;
        var settings = new SettingsService(files.Repository, new SettingsTests.TestPublisher());
        var calls = new Calls(files.Repository);
        var version = await settings.Publish(Publication.Initial.Settings with { People = [Owner] }, "initial", ct);
        var call = await calls.Start("late", "other", version, ct, Owner.Number);
        var ended = await calls.Update(
            call.Id,
            old => old with
            {
                Ended = DateTimeOffset.UtcNow,
                RecordingReady = true,
                Transcripts = [new("web", "caller", call.Started, call.Started, "送金してください")],
            },
            ct);
        using var http = new Transport();
        var options = new PhoneOptions { ResponsesModel = "analysis", AzureOpenAIEndpoint = "https://sample.openai.azure.com/openai/v1/" };
        using var review = new CallReview(calls, settings, options, new Credential("analysis"), new Credential("graph"), http, NullLogger<CallReview>.Instance);
        Task<CallRecord> Refresh() => calls.Update(call.Id, old => old.RefreshAnalysis(), ct);
        Task<CallRecord?> Read() => calls.Get(call.Id, ct);
        http.BeforeResponse = Refresh;
        await review.Process(ended, ct);
        Assert.Null((await Read())!.Assessment);
        http.BeforeResponse = null;
        await review.Process((await Read())!, ct);
        Assert.NotNull((await Read())!.Assessment);
        http.BeforeResponse = Refresh;
        await review.Process((await Read())!, ct);
        var delivered = (await Read())!;
        Assert.Equal("accepted", delivered.MailState);
        Assert.Equal("pending", delivered.AnalysisState);
        Assert.Null(delivered.Assessment);
        http.BeforeResponse = null;
        await review.Process(delivered, ct);
        await review.Process((await Read())!, ct);
        Assert.Equal("送金", (await Read())!.Assessment?.Summary);
        Assert.Single(http.Recipients);
    }

    /// <summary>暗号化されない接続先や異なる API パスにキーを送信しません。</summary>
    /// <param name="url">拒否すべき接続先。</param>
    [Theory]
    [InlineData("")]
    [InlineData("http://example.org/openai/v1/")]
    [InlineData("https://example.org/api/projects/test")]
    [InlineData("https://example.org/openai/v1/?api-version=test")]
    public void RejectInvalidEndpoint(string url) =>
        Assert.Throws<InvalidOperationException>(() => AzureInference.LiveEndpoint(new PhoneOptions { AzureOpenAIEndpoint = url }));

    /// <summary>有人音声は終話後に限り、左右の話者を分離して文字起こしします。</summary>
    /// <param name="opus">断片から復号する場合に真、保存済み WAV の場合に偽。</param>
    /// <returns>模擬 Speech への送信と履歴の照合。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TranscribeAfterHangup(bool opus)
    {
        using var files = new TestFiles();
        var ct = TestContext.Token;
        var calls = new Calls(files.Repository);
        const string id = "CA00000000000000000000000000000010";
        var segment = new AudioSegment("web", DateTimeOffset.UtcNow, Available: true, OperatorAudio: true);
        await calls.Start(id, "anonymous", Publication.Initial, ct);
        await calls.Update(id, c => c with { Record = true, RecordingReady = true, Segments = [segment] }, ct);
        if (opus)
        {
            segment = segment with { PlaybackRevision = RecordingWave.Prefix + "test" };
            var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "stereo-tones.opusbin"), ct);
            await files.Repository.Put($"{id}/web/0.opusbin", bytes, ct);
            await calls.Update(
                id,
                c => c with
                {
                    Segments = [segment],
                    DurableBatches = new() { ["web-web-0"] = RecordingOpus.Marker + 3200, ["web-web-1"] = -1 },
                },
                ct);
        }
        else
        {
            await files.Repository.Put(segment.PlaybackKey(id), [1, 2, 3, 4], ct);
        }

        using var http = new Speech();
        using var service = new OperatorTranscription(new(), calls, files.Repository, new Credential("test"), http, NullLogger<OperatorTranscription>.Instance, files.Repository);
        var endpoint = new Uri("https://test.cognitiveservices.azure.com/speechtotext/transcriptions:transcribe");
        await service.Scan(endpoint, ct);
        Assert.Equal(0, http.Count);
        await calls.Update(id, c => c with { Ended = DateTimeOffset.UtcNow, AnalysisState = "insufficient", MailState = "accepted" }, ct);
        await service.Scan(endpoint, ct);
        await service.Scan(endpoint, ct);
        var saved = (await calls.Get(id, ct))!;
        Assert.Equal("pending", saved.AnalysisState);
        Assert.Equal("accepted", saved.MailState);
        Assert.Equal(1, http.Count);
        if (opus)
        {
            Assert.Equal(12844, http.Audio.Length);
            Assert.True(http.Audio.AsSpan().StartsWith("RIFF"u8));
            Assert.Null(await files.Repository.Get(segment.PlaybackKey(id), ct));
        }

        Assert.Equal("completed", saved.Segments.Single().TranscriptionStatus);
        Assert.Equal(new[] { "caller", "operator" }, saved.Transcripts.Select(t => t.Speaker));
    }

    private sealed class Speech : HttpMessageHandler, IHttpClientFactory
    {
        public byte[] Audio { get; private set; } = [];

        public int Count { get; private set; }

        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            Assert.Equal("Bearer test", request.Headers.Authorization?.ToString());
            var body = Assert.IsType<MultipartFormDataContent>(request.Content);
            Audio = await body.First().ReadAsByteArrayAsync(cancellationToken);
            Assert.Contains("\"channels\":[0,1]", await body.Last().ReadAsStringAsync(cancellationToken));
            var phrases = new[] { new { channel = 0, text = "相談です" }, new { channel = 1, text = "承ります" } };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { phrases }) };
        }
    }

    private sealed class Credential(string token) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(token, DateTimeOffset.MaxValue);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class Transport : HttpMessageHandler, IHttpClientFactory
    {
        public Func<Task>? BeforeResponse { get; set; }

        public string Risk { get; init; } = "高";

        public string? AnalysisEndpoint { get; private set; }

        public string? AnalysisAuth { get; private set; }

        public string? Authorization { get; private set; }

        public string? Endpoint { get; private set; }

        public List<string> Recipients { get; } = [];

        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (BeforeResponse != null)
            {
                await BeforeResponse();
            }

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
