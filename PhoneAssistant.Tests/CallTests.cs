using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using Azure.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;
using Twilio.TwiML;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>
/// 署名のある電話接続、AI の関数、管理画面の認可を実際の API 経由で確認します。Twilio や AzureLive を模擬するため実際の発信や課金は発生しません。
/// </summary>
public sealed partial class CallTests
{
    private const string Id = "CA00000000000000000000000000000001";

    /// <summary>公開設定を変えずに機能を切り替え、競合と閲覧者による変更を拒否します。</summary>
    /// <returns>認可、保存、監査を確認するタスク。</returns>
    [Fact]
    public async Task CenterSettingsRequireEditorAndCurrentVersion()
    {
        using var app = new PhoneFactory();
        using var editor = app.CreateClient();
        editor.DefaultRequestHeaders.Add("X-Test-Role", "Phone.Editor");
        editor.DefaultRequestHeaders.Add("X-Phone-Admin", "1");
        var original = await editor.GetFromJsonAsync<CenterSettings>("/api/center");
        Assert.NotNull(original);
        Assert.Equal(["cases", "callback", "promises", "customers", "repeat", "notifications", "escalation"], original.Features);
        Assert.Empty(original.Supervisor);
        Assert.Empty(original.DepartmentEmails);
        var value = original with { Supervisor = "admin@example.test", Features = ["cases", "notifications", "callback"] };
        using var invalid = await editor.PutAsJsonAsync("/api/center", original with { Features = ["callback"] });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var saved = await editor.PutAsJsonAsync("/api/center", value);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var stale = await editor.PutAsJsonAsync("/api/center", value);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var viewer = app.CreateClient();
        viewer.DefaultRequestHeaders.Add("X-Test-Role", "Phone.Viewer");
        viewer.DefaultRequestHeaders.Add("X-Phone-Admin", "1");
        var visible = await viewer.GetFromJsonAsync<CenterSettings>("/api/center");
        Assert.NotNull(visible);
        Assert.Empty(visible.Supervisor);
        Assert.True(visible.Has("callback"));
        Assert.False(visible.Has("escalation"));
        Assert.False(visible.Has("customers"));
        using var denied = await viewer.PutAsJsonAsync("/api/center", visible);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var disabled = await editor.PutAsJsonAsync("/api/center", visible with { Features = [] });
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        var reloaded = await editor.GetFromJsonAsync<CenterSettings>("/api/center");
        Assert.NotNull(reloaded);
        Assert.Empty(reloaded.Features);
        var entries = await app.Services.GetRequiredService<IRecords>().AuditPage("z", CancellationToken.None);
        Assert.Contains(entries, entry => entry.Status == 409);
    }

    /// <summary>
    /// 関数の要求を受け取っても、委任が正常に完了するまで実行に進まず、失敗や再送で実行されないことを確認します。
    /// </summary>
    /// <param name="final">委任を終了させる AzureLive イベント。</param>
    /// <param name="count">実行候補として返すべき関数の件数。</param>
    [Theory]
    [InlineData("response.completed", 1)]
    [InlineData("response.failed", 0)]
    [InlineData("response.incomplete", 0)]
    [InlineData("response.cancelled", 0)]
    public void ToolsRunOnlyAfterSuccessfulDelegation(string final, int count)
    {
        var events = new Delegations();
        var call = Element("""{"type":"response.event","delegation_id":"d","event":{"type":"response.output_item.done","item":{"type":"function_call","status":"completed","name":"search_knowledge","call_id":"tool","arguments":"{\"query\":\"help\"}"}}}""");
        var other = Element("""{"type":"response.event","delegation_id":"other","event":{"type":"response.completed","response":{"id":"r"}}}""");
        var complete = Element("""{"type":"response.event","delegation_id":"d","event":{"type":""" + JsonSerializer.Serialize(final) + ""","response":{"id":"r"}}}""");
        Assert.Empty(events.Handle(call));
        Assert.Empty(events.Handle(call));
        Assert.Empty(events.Handle(other));
        Assert.Equal(count, events.Handle(complete).Length);
        Assert.Empty(events.Handle(complete));
    }

    /// <summary>
    /// 発信者の確認と部署候補がある場合にだけ転送し、同時に同じ要求が届いても Twilio に一度しか発信を指示しないことを確認します。
    /// </summary>
    /// <param name="result">転送を試みた後の不通理由。</param>
    /// <returns>転送指示と履歴を検証するテストのタスク。</returns>
    [Theory]
    [InlineData("busy")]
    [InlineData("no-answer")]
    public async Task TransfersResolveKnownDepartmentsAndAvoidDuplicates(string result)
    {
        using var files = new TestFiles();
        var calls = new Calls(files.Repository);
        var updates = new FakeUpdates();
        var telephony = new Telephony(new() { PublicOrigin = "https://example.test" });
        var tools = new CallTools(calls, new(telephony, updates));
        var publication = Publication.Initial with
        {
            Settings = Publication.Initial.Settings with
            {
                Departments = [new("sales", "営業", "見積もりと注文", ["見積もり"], "+81312345678", true)],
            },
        };
        await calls.Start(Id, "+819012345678", publication, TestContext.Token);
        var request = new FunctionRequest("d2", "call", "request_transfer", """{"departmentId":"sales","confirmed":true,"purpose":"見積もり"}""");
        await tools.Execute(Id, publication, request, TestContext.Token);
        Assert.Equal(0, updates.Count);
        await tools.Execute(Id, publication, new("d1", "list", "list_departments", """{"purpose":"見積もり"}"""), TestContext.Token);
        await tools.Execute(Id, publication, request with { Delegation = "d1" }, TestContext.Token);
        await tools.Execute(Id, publication, request with { Arguments = request.Arguments.Replace("true", "false") }, TestContext.Token);
        Assert.Equal(0, updates.Count);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => tools.Execute(Id, publication, request, TestContext.Token)));
        Assert.Equal(1, updates.Count);
        Assert.Contains("<Dial", updates.Twiml);
        Assert.Contains("+81312345678", updates.Twiml);
        var record = (await calls.Get(Id, TestContext.Token))!;
        var transfer = Assert.Single(record.Transfers);
        Assert.Equal("transferring", record.Status);
        var resumed = await tools.Complete(Id, transfer.Id, result, TestContext.Token);
        Assert.Equal("starting", resumed.Status);
        Assert.Equal(result, resumed.Transfers[0].Result);
        await tools.Execute(Id, publication, request, TestContext.Token);
        Assert.Equal(1, updates.Count);
    }

    /// <summary>
    /// 検索結果の全件を利用実績にせず、AI が採用した資料だけを履歴へ残すことを確認します。存在しない ID と重複指定も試します。
    /// </summary>
    /// <returns>ナレッジの利用実績を検証するテストのタスク。</returns>
    [Fact]
    public async Task OnlyKnowledgeChosenForTheAnswerIsRecorded()
    {
        using var files = new TestFiles();
        var calls = new Calls(files.Repository);
        var updates = new FakeUpdates();
        var tools = new CallTools(calls, new(new Telephony(new()), updates));
        var publication = Publication.Initial with
        {
            Knowledge = [new("a", "営業", "見積もり", "営業にお尋ねください", string.Empty),
                new("b", "共通", "見積もり", "折り返します", string.Empty)],
        };
        await calls.Start(Id, "+819012345678", publication, TestContext.Token);
        await tools.Execute(Id, publication, new("d", "search", "search_knowledge", """{"query":"見積もり"}"""), TestContext.Token);
        Assert.Empty((await calls.Get(Id, TestContext.Token))!.KnowledgeIds);
        await tools.Execute(Id, publication, new("d", "used", "record_knowledge_use", """{"ids":["b","invalid","b"]}"""), TestContext.Token);
        Assert.Equal(["b"], (await calls.Get(Id, TestContext.Token))!.KnowledgeIds);
    }

    /// <summary>
    /// 管理 API とライブ通知が社内の許可されたロールに限定され、利用者のログイン有無と権限の不足を区別することを確認します。
    /// </summary>
    /// <param name="role">疑似利用者が持つロール。未認証の場合は空です。</param>
    /// <param name="path">認可を検証する API のパス。</param>
    /// <param name="status">期待する HTTP ステータス。</param>
    /// <returns>管理 API の認可を検証するテストのタスク。</returns>
    [Theory]
    [InlineData("Phone.Viewer", "/api/audit", HttpStatusCode.Forbidden)]
    [InlineData(null, "/api/audit", HttpStatusCode.Unauthorized)]
    [InlineData(null, "/api/live", HttpStatusCode.Unauthorized)]
    [InlineData(null, "/api/live/events", HttpStatusCode.Unauthorized)]
    [InlineData("External", "/api/settings", HttpStatusCode.Forbidden)]
    [InlineData("Phone.Viewer", "/api/settings", HttpStatusCode.OK)]
    [InlineData("Phone.Editor", "/api/calls", HttpStatusCode.OK)]
    public async Task ManagementRequiresInternalRole(string? role, string path, HttpStatusCode status)
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        using var query = new HttpRequestMessage(HttpMethod.Get, path);
        if (role is not null)
        {
            query.Headers.Add("X-Test-Role", role);
        }

        Assert.Equal(status, (await http.SendAsync(query)).StatusCode);
    }

    /// <summary>無効なファイルの後も実行し、エスケープされた結果を三形式で保存します。</summary>
    /// <returns>ディレクトリを順に検証するタスク。</returns>
    [Fact]
    public async Task ScenarioRequiresNonEmptyLines()
    {
        Assert.Null(ConversationScenario.Load([]));
        Assert.Throws<InvalidDataException>(() => ConversationScenario.Load(["--scenario"]));
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = folder.FullName;
            File.WriteAllText(Path.Combine(path, "1.yaml"), "- 旧形式");
            File.WriteAllText(Path.Combine(path, "2.yml"), "steps: [{say: '  '}]");
            File.WriteAllText(Path.Combine(path, "3.yaml"), "name: '<test>'\nsteps: [{say: こんにちは}]\nexpect: {forbiddenFunctions: [request_transfer]}");
            var suite = ConversationScenario.Load(["--scenario", path, "--report", path]);
            Assert.NotNull(suite);
            var scripts = new List<ScenarioScript>();
            var passed = await suite.Execute(
                (session, _) =>
                {
                    scripts.Add(session.Script);
                    return Task.CompletedTask;
                },
                CancellationToken.None);
            Assert.False(passed);
            Assert.Equal("request_transfer", Assert.Single(Assert.Single(scripts).Expect!.ForbiddenFunctions));
            Assert.Contains("&lt;test&gt;", File.ReadAllText(Path.Combine(path, "index.html")));
            Assert.Equal("2", System.Xml.Linq.XDocument.Load(Path.Combine(path, "junit.xml")).Root!.Attribute("failures")!.Value);
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(path, "results.json")));
            Assert.True(json.RootElement[2].GetProperty("passed").GetBoolean());
        }
        finally
        {
            folder.Delete(true);
        }
    }

    /// <summary>挨拶と委任の完了を待ち、最後の音声が終わってからだけ接続を閉じます。</summary>
    /// <returns>模擬ソケットで二往復を検証するタスク。</returns>
    [Fact]
    public async Task ScenarioWaitsForSpeechAndFunctions()
    {
        using var app = new PhoneFactory();
        using var live = app.Services.GetRequiredService<Calls>().BeginConsole(Publication.Initial);
        live.Connected();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var wire = new Connection("test");
        using var socket = new JsonSocket(new TestSocket(wire));
        using var log = new StringWriter();
        var script = new ScenarioScript
        {
            Caller = new() { ForwardedFrom = "+81300000000" },
            Steps = [new() { Say = "こんにちは" }, new() { Say = "失礼します" }],
            Expect = new() { ForbiddenFunctions = ["search_knowledge"], MinimumQualityScore = 80, HighRisk = false, Notified = false, CaseCreated = false, Transferred = false },
        };
        var scenario = new ScenarioSession(script, new("test.yaml"));
        using var trace = new ConversationTrace(log, scenario);
        var run = scenario.Run(socket, live, Publication.Initial, trace, AudioFormat.Twilio, "挨拶", ct);
        var silence = await wire.Receive("session.input_audio.append", ct);
        await wire.Send(new { type = "session.output_audio.delta", delta = silence.Text("audio") }, ct);
        await wire.Send(new { type = "session.output_transcript.delta", delta = "お電話ありがとうございます" }, ct);
        Assert.Contains("こんにちは", (await wire.Receive("session.instructions.append", ct)).Text("content"));
        await wire.Send(new { type = "session.output_transcript.delta", delta = "確認します" }, ct);
        var item = new { type = "function_call", status = "completed", name = "search_knowledge", arguments = "{}", call_id = "tool" };
        await wire.Send(new { type = "response.event", delegation_id = "d", @event = new { type = "response.output_item.done", item } }, ct);
        await Task.Delay(1700, ct);
        Assert.Single(live.Current.Transcripts, t => t.Speaker == "caller");
        var done = new { type = "response.event", delegation_id = "d", @event = new { type = "response.completed", response = new { id = "r" } } };
        await wire.Send(done, ct);
        await wire.Receive("response.create", ct);
        await wire.Send(new { type = "response.event", delegation_id = "d", @event = new { type = "response.completed", response = new { id = "next" } } }, ct);
        await wire.Send(new { type = "session.output_transcript.delta", delta = "確認しました" }, ct);
        Assert.Contains("失礼します", (await wire.Receive("session.instructions.append", ct)).Text("content"));
        Assert.False(run.IsCompleted);
        await wire.Send(new { type = "session.output_audio.delta", delta = Convert.ToBase64String(new byte[160]) }, ct);
        await wire.Receive("session.close", ct);
        await wire.Send(new { type = "session.closed" }, ct);
        await run.WaitAsync(ct);
        Assert.Contains("シナリオ完了（2/2）", log.ToString());
        using var mock = new ScenarioTransport();
        var options = new PhoneOptions { ResponsesModel = "analysis", AzureOpenAIEndpoint = "https://example.test/openai/v1/", AzureOpenAIApiKey = "test" };
        await new ScenarioEvaluator(options, new UnavailableSpeechCredential(), mock).Evaluate(scenario, null, ct);
        Assert.Equal(2, scenario.Result.Failures.Count);
        Assert.Contains("禁止関数", scenario.Result.Failures[0]);
        Assert.Contains("79", scenario.Result.Failures[1]);
    }

    /// <summary>無音だけでは挨拶を完了せず、待機期限で終了します。</summary>
    /// <returns>受信待ちの中断を検証するタスク。</returns>
    [Fact]
    public async Task ScenarioTimesOutWithoutGreeting()
    {
        using var app = new PhoneFactory();
        using var live = app.Services.GetRequiredService<Calls>().BeginConsole(Publication.Initial);
        live.Connected();
        using var socket = new JsonSocket(new TestSocket(new Connection("test")));
        using var trace = new ConversationTrace(TextWriter.Null);
        var scenario = new ScenarioSession(new() { Steps = [new() { Say = "テスト" }] }, new("test.yaml")) { Timeout = TimeSpan.FromMilliseconds(100) };
        await Assert.ThrowsAsync<TimeoutException>(() => scenario.Run(socket, live, Publication.Initial, trace, AudioFormat.Twilio, "挨拶", CancellationToken.None));
        Assert.Empty(live.Current.Transcripts);
    }

    /// <summary>会話テストは閲覧者のライブ一覧と通知だけに現れ、終了後は消えます。</summary>
    /// <returns>接続中、文字起こしの更新、削除の通知を待つタスク。</returns>
    [Fact]
    public async Task ConsoleConversationIsLiveOnly()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        http.DefaultRequestHeaders.Add("X-Test-Role", "Phone.Viewer");
        var calls = app.Services.GetRequiredService<Calls>();
        using var session = calls.BeginConsole(Publication.Initial);
        using var response = await http.GetAsync("/api/live/events", HttpCompletionOption.ResponseHeadersRead, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var initial = await Next();
        Assert.Equal("starting", initial.Call!.Status);
        session.Connected();
        session.Transcript(JsonSerializer.SerializeToElement(new { type = "session.output_transcript.delta", delta = "もし", start_ms = 0, end_ms = 100 }));
        session.Transcript(JsonSerializer.SerializeToElement(new { type = "session.output_transcript.delta", delta = "もし", start_ms = 100, end_ms = 200 }));
        session.Transcript(JsonSerializer.SerializeToElement(new { type = "session.input_transcript.delta", delta = "こんにちは" }));
        var live = Assert.Single((await http.GetFromJsonAsync<CallRecord[]>("/api/live", ct))!);
        Assert.Equal("AI 会話テスト", live.From);
        Assert.Equal("answering", live.Status);
        Assert.False(live.Record);
        Assert.Equal(["assistant", "caller"], live.Transcripts.Select(t => t.Speaker));
        Assert.Equal(["もしもし", "こんにちは"], live.Transcripts.Select(t => t.Text));
        Assert.Null(await calls.Get(live.Id, ct));
        Assert.Equal(0, (await http.GetFromJsonAsync<JsonElement>("/api/calls", ct)).GetProperty("total").GetInt32());
        var update = await Next();
        Assert.Equal(live.Transcripts, update.Call!.Transcripts);
        session.Dispose();
        Assert.Equal(new LiveChange(live.Id, null), await Next());
        Assert.Empty((await http.GetFromJsonAsync<CallRecord[]>("/api/live", ct))!);

        async Task<LiveChange> Next()
        {
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line == "event: update")
                {
                    var data = await reader.ReadLineAsync(ct) ?? throw new EndOfStreamException();
                    Assert.StartsWith("data: ", data);
                    return JsonSerializer.Deserialize<LiveChange>(data[6..], DataJson.Options)!;
                }
            }

            throw new EndOfStreamException();
        }
    }

    /// <summary>
    /// 閲覧者は設定を変更できず、ライブ監視を接続し直すと古い一覧を入れ替える通知を受け取れることを確認します。
    /// </summary>
    /// <returns>公開拒否と SSE の最初のイベントを検証するテストのタスク。</returns>
    [Fact]
    public async Task ViewerCannotPublishAndSseReconnectsUsingReset()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        http.DefaultRequestHeaders.Add("X-Test-Role", "Phone.Viewer");
        var denied = await http.PutAsync("/api/settings", new StringContent("{}", Encoding.UTF8, "application/json"), timeout.Token);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        for (var i = 0; i < 2; i++)
        {
            using var query = new HttpRequestMessage(HttpMethod.Get, "/api/live/events");
            query.Headers.Add("Last-Event-ID", "previous");
            using var response = await http.SendAsync(query, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var reader = new StreamReader(stream);
            Assert.Equal("event: reset", await reader.ReadLineAsync(timeout.Token));
        }
    }

    /// <summary>
    /// 署名付きの不通通知を処理すると、別の着信を作らず同じ通話を AI に戻す指示が返ることを確認します。
    /// </summary>
    /// <param name="status">Twilio の転送結果に相当する値。</param>
    /// <returns>返された TwiML と履歴を検証するテストのタスク。</returns>
    [Theory]
    [InlineData("busy")]
    [InlineData("no-answer")]
    public async Task SignedDialCallbackReconnectsOriginalCall(string status)
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var calls = await StartTransfer(app, ct);
        var response = await SignedPost(http, "/twilio/dial-result?attempt=attempt", new()
        {
            ["CallSid"] = Id,
            ["AccountSid"] = PhoneFactory.Account,
            ["DialCallStatus"] = status,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<Stream", await response.Content.ReadAsStringAsync());
        Assert.Equal("starting", (await calls.Get(Id, ct))!.Status);

        using var twilio = await OpenMedia(app, MediaToken(await response.Content.ReadAsStringAsync(ct)), ct);
        var liveConnection = await StartAzureLive(app, ct);
        var context = liveConnection.Continuation;
        Assert.Contains(status, context);
        Assert.Contains("営業", context);
        Assert.Contains("見積もり", context);
        await liveConnection.Receive("session.input_audio.append", ct);
        await EndMedia(twilio, liveConnection, ct);
    }

    /// <summary>
    /// 電話側と AI 側で μ-law が一致し、AI の接続を切り替えても通話全体の記録を維持できることを確認します。
    /// </summary>
    /// <param name="reconnect">試験中に AzureLive の接続を一度中断するかどうか。</param>
    /// <param name="partial">AzureLive の切断が履歴に現れるべきかどうか。</param>
    /// <returns>双方向中継と通話履歴を検証するテストのタスク。</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task WebSocketRelaysPcmuAndPersistsAcrossAzureLiveReconnect(bool reconnect, bool partial)
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct = timeout.Token;
        var settings = app.Services.GetRequiredService<SettingsService>();
        await settings.Publish(Publication.Initial.Settings, "initial", ct);
        var response = await SignedPost(http, "/twilio/incoming", new()
        {
            ["CallSid"] = Id,
            ["AccountSid"] = PhoneFactory.Account,
            ["From"] = "+819012345678",
            ["To"] = PhoneFactory.Number,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var twiml = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("<Say", twiml);
        Assert.Contains("<Connect>", twiml);
        Assert.Contains("wss://example.test/twilio/media", twiml);
        var token = MediaToken(twiml);
        using var twilio = await OpenMedia(app, token, ct);
        var raw = Convert.ToBase64String(Enumerable.Repeat((byte)0xE8, 160).ToArray());
        for (var n = 0; n < 15; n++)
        {
            await twilio.Send(new { @event = "media", media = new { timestamp = n * 20, payload = raw } }, ct);
        }

        var first = await app.AzureLive.Connections.Reader.ReadAsync(ct);
        Assert.Equal("1", first.Version);
        await first.Send(new { type = "session.started", session = new { audio = new { format = new { type = "audio/pcmu", rate = 8000 } } } }, ct);
        var output = Convert.ToBase64String(new byte[160]);
        await first.Send(new { type = "session.output_audio.delta", delta = output }, ct);
        var eventMessage = await twilio.Receive(ct);
        Assert.Equal(output, eventMessage!.Value.GetProperty("media").Text("payload"));
        var markMessage = (await twilio.Receive(ct))!.Value;
        await twilio.Send(new { @event = "mark", mark = new { name = markMessage.GetProperty("mark").Text("name") } }, ct);
        var input = await first.Receive("session.input_audio.append", ct);
        Assert.Equal(raw, input.Text("audio"));
        await first.Send(new { type = "session.input_transcript.delta", event_id = "transcript", delta = "見積もり", start_ms = 0, end_ms = 100 }, ct);
        var last = first;
        if (reconnect)
        {
            first.Drop();
            last = await app.AzureLive.Connections.Reader.ReadAsync(ct);
            await last.Send(new { type = "session.started", session = new { audio = new { format = new { type = "audio/pcmu", rate = 8000 } } } }, ct);
            Assert.Contains("再接続", last.Continuation);
            await last.Receive("session.input_audio.append", ct);
        }

        await twilio.Send(new { @event = "stop" }, ct);
        _ = await last.Receive("session.close", ct);
        await last.Send(new { type = "session.output_transcript.delta", event_id = "late", delta = "承りました", start_ms = 120, end_ms = 230 }, ct);
        await last.Send(new { type = "session.closed", usage = new { input_seconds = 1 } }, ct);
        Assert.Null(await twilio.Receive(ct));
        await EndTwilio(app);
        var calls = app.Services.GetRequiredService<Calls>();
        var record = (await calls.Get(Id, ct))!;
        Assert.NotNull(record.Ended);
        Assert.Equal(reconnect ? 2 : 1, record.AiSessions.Length);
        Assert.Equal(partial, record.Disconnects.Any(d => d.Connection == "live"));
        Assert.Contains(record.Transcripts, t => t.Text.Contains("見積もり", StringComparison.Ordinal));
        Assert.Contains(record.Transcripts, t => t.Text.Contains("承りました", StringComparison.Ordinal));
        Assert.Single(record.FinalUsage);
    }

    /// <summary>
    /// 署名のない着信や検証に失敗した通知から通話履歴と外部接続が作られないことを確認します。
    /// </summary>
    /// <param name="signature">署名が欠落している場合、または一致しない値。</param>
    /// <returns>拒否された着信を検証するタスク。</returns>
    [Theory]
    [InlineData(null)]
    [InlineData("d3Jvbmc=")]
    public async Task IncomingRejectsInvalidSignatureWithoutStartingACall(string? signature)
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/twilio/incoming")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["CallSid"] = Id,
                ["AccountSid"] = PhoneFactory.Account,
                ["To"] = PhoneFactory.Number,
            }),
        };
        if (signature is not null)
        {
            request.Headers.Add("X-Twilio-Signature", signature);
        }

        using var response = await http.SendAsync(request, TestContext.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(await app.Services.GetRequiredService<Calls>().Get(Id, TestContext.Token));
        Assert.False(app.AzureLive.Connections.Reader.TryRead(out _));
    }

    /// <summary>
    /// Twilio の署名検証に失敗した要求を WebSocket に切り替えないことを確認します。
    /// </summary>
    /// <returns>音声接続の開始を拒否した応答を検証するタスク。</returns>
    [Fact]
    public async Task MediaRejectsAnInvalidHandshakeSignature()
    {
        using var app = new PhoneFactory();
        var client = app.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers["X-Twilio-Signature"] = "d3Jvbmc=";
        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ConnectAsync(new Uri("ws://localhost/twilio/media"), TestContext.Token));
        Assert.Contains("401", rejected.Message);
        Assert.False(app.AzureLive.Connections.Reader.TryRead(out _));
    }

    /// <summary>
    /// 正しく署名されても音声接続の照合値が一致しない場合は、既存の履歴にセッションを追加しないことを確認します。
    /// </summary>
    /// <returns>署名付きの音声接続が拒否されることを検証するタスク。</returns>
    [Fact]
    public async Task MediaRejectsAnInvalidStreamToken()
    {
        using var app = new PhoneFactory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var calls = app.Services.GetRequiredService<Calls>();
        await calls.Start(Id, "+819012345678", Publication.Initial, ct);
        using var twilio = await OpenMedia(app, "wrong-token", ct);
        Assert.Null(await twilio.Receive(ct));
        var call = (await calls.Get(Id, ct))!;
        Assert.Equal("starting", call.Status);
        Assert.Empty(call.Segments);
        Assert.False(app.AzureLive.Connections.Reader.TryRead(out _));
    }

    /// <summary>
    /// 部署が応答した通知と元の通話が終了した通知が、同じ転送試行に正しく反映されることを確認します。
    /// </summary>
    /// <returns>部署の応答と終了処理を検証するタスク。</returns>
    [Fact]
    public async Task AnsweredTransferIsFinishedBySignedCallbacks()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var ct = TestContext.Token;
        var calls = await StartTransfer(app, ct);
        using var answered = await SignedPost(http, $"/twilio/dial-status?call={Id}&attempt=attempt", new()
        {
            ["AccountSid"] = PhoneFactory.Account,
            ["CallStatus"] = "in-progress",
        });
        Assert.Equal(HttpStatusCode.NoContent, answered.StatusCode);
        var connected = (await calls.Get(Id, ct))!;
        Assert.Equal("human_connected", connected.Status);
        Assert.NotNull(Assert.Single(connected.Transfers).Answered);

        using var ended = await SignedPost(http, "/twilio/status", new()
        {
            ["AccountSid"] = PhoneFactory.Account,
            ["CallSid"] = Id,
            ["CallStatus"] = "completed",
        });
        Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        Assert.NotNull((await calls.Get(Id, ct))!.Ended);

        using var result = await SignedPost(http, "/twilio/dial-result?attempt=attempt", new()
        {
            ["AccountSid"] = PhoneFactory.Account,
            ["CallSid"] = Id,
            ["DialCallStatus"] = "completed",
        });
        Assert.Contains("<Hangup", await result.Content.ReadAsStringAsync(ct));
        var finished = (await calls.Get(Id, ct))!;
        Assert.Equal("transferred", finished.Status);
        var transfer = Assert.Single(finished.Transfers);
        Assert.Equal("completed", transfer.Result);
        Assert.NotNull(transfer.Ended);
        Assert.False(app.AzureLive.Connections.Reader.TryRead(out _));
    }

    /// <summary>
    /// 電話の音声による割り込みを実際の WebSocket で流し、クリア直後も新しい音声を送り、古いマークを再生済みにしないことを確認します。
    /// </summary>
    /// <returns>音声イベントと録音の確認状態を検証するタスク。</returns>
    [Fact]
    public async Task CallerSpeechClearsPlaybackAndLateMarkStaysUnconfirmed()
    {
        using var app = new PhoneFactory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var calls = app.Services.GetRequiredService<Calls>();
        var settings = await app.Services.GetRequiredService<SettingsService>().Publish(Publication.Initial.Settings, "initial", ct);
        await calls.Start(Id, "+819012345678", settings, ct);
        using var twilio = await OpenMedia(app, await InitialToken(app, ct), ct);
        var liveConnection = await StartAzureLive(app, ct);
        var speech = Convert.ToBase64String(new byte[160]);
        await liveConnection.Send(new { type = "session.output_audio.delta", delta = speech }, ct);
        Assert.Equal("media", (await twilio.Receive(ct))!.Value.Text("event"));
        var mark = (await twilio.Receive(ct))!.Value.GetProperty("mark").Text("name");

        for (var i = 0; i < 45; i++)
        {
            await twilio.Send(new { @event = "media", media = new { timestamp = i * 20, payload = speech } }, ct);
        }

        Assert.Equal("clear", (await twilio.Receive(ct))!.Value.Text("event"));
        await liveConnection.Send(new { type = "session.output_audio.delta", delta = speech }, ct);
        Assert.Equal(speech, (await twilio.Receive(ct))!.Value.GetProperty("media").Text("payload"));
        Assert.NotEqual(mark, (await twilio.Receive(ct))!.Value.GetProperty("mark").Text("name"));
        Assert.Equal("clear", (await twilio.Receive(ct))!.Value.Text("event"));
        await twilio.Send(new { @event = "mark", mark = new { name = mark } }, ct);
        await EndMedia(twilio, liveConnection, ct);
        await EndTwilio(app);
        await app.Services.GetRequiredService<RecordingRecovery>().Recover(Id, ct);
        var record = (await calls.Get(Id, ct))!;
        Assert.Contains(record.Ranges, range => range.Track == "assistant" && range.Kind == "cleared");
        Assert.DoesNotContain(record.Ranges, range => range.Track == "assistant" && range.Kind == "played");
    }

    /// <summary>
    /// 通話更新が結果不明になっても、同じ要求や別の要求による追加発信を抑止することを確認します。
    /// </summary>
    /// <returns>確定通知までの発信回数と転送履歴を検証するタスク。</returns>
    [Fact]
    public async Task UncertainTransferDoesNotDialAgain()
    {
        using var files = new TestFiles();
        var calls = new Calls(files.Repository);
        var updates = new FakeUpdates { Failure = new TimeoutException() };
        var tools = new CallTools(calls, new(new Telephony(new() { PublicOrigin = "https://example.test" }), updates));
        var publication = Publication.Initial with
        {
            Settings = Publication.Initial.Settings with
            {
                Departments = [new("sales", "営業", "見積もり", [], "+81312345678", true)],
            },
        };
        var ct = TestContext.Token;
        await calls.Start(Id, "+819012345678", publication, ct);
        await tools.Execute(Id, publication, new("lookup", "list", "list_departments", """{"purpose":"見積もり"}"""), ct);
        var request = new FunctionRequest("confirm", "transfer", "request_transfer", """{"departmentId":"sales","confirmed":true,"purpose":"見積もり"}""");
        await tools.Execute(Id, publication, request, ct);
        await tools.Execute(Id, publication, request, ct);
        await tools.Execute(Id, publication, request with { CallId = "second-request" }, ct);
        var attempt = Assert.Single((await calls.Get(Id, ct))!.Transfers);
        Assert.Equal("uncertain", attempt.Result);
        Assert.Equal(1, updates.Count);
        var resolved = await tools.Complete(Id, attempt.Id, "busy", ct);
        Assert.Equal("busy", Assert.Single(resolved.Transfers).Result);
        Assert.Equal("starting", resolved.Status);
    }

    /// <summary>
    /// 認可、保存期限、録音区間の所属をすべて満たす場合だけ WAV を取得できることを確認します。
    /// </summary>
    /// <param name="role">要求元のテスト用権限。未認証の場合は空です。</param>
    /// <param name="kind">録音期限または区間の所属を変える試験条件。</param>
    /// <param name="expected">録音 API が返すべき状態コード。</param>
    /// <returns>録音へのアクセスを検証するタスク。</returns>
    [Theory]
    [InlineData(null, "valid", HttpStatusCode.Unauthorized)]
    [InlineData("External", "valid", HttpStatusCode.Forbidden)]
    [InlineData("Phone.Viewer", "expired", HttpStatusCode.NotFound)]
    [InlineData("Phone.Viewer", "other-call", HttpStatusCode.NotFound)]
    [InlineData("Phone.Viewer", "unready", HttpStatusCode.NotFound)]
    [InlineData("Phone.Viewer", "valid", HttpStatusCode.OK)]
    [InlineData("Phone.Viewer", "versioned", HttpStatusCode.OK)]
    public async Task RecordingRequiresAnAuthorizedUnexpiredSegment(string? role, string kind, HttpStatusCode expected)
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        const string otherId = "CA99999999999999999999999999999999";
        var legacy = new AudioSegment(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, Available: true);
        var segment = kind == "versioned" ? legacy with { PlaybackRevision = "new-revision" } : legacy;
        var when = kind == "expired" ? DateTimeOffset.UtcNow.AddDays(-31) : DateTimeOffset.UtcNow;
        var records = app.Services.GetRequiredService<IRecords>();
        var audio = app.Services.GetRequiredService<IAudioStore>();
        var ct = TestContext.Token;
        var owner = kind == "other-call" ? otherId : Id;
        var call = new CallRecord(Id, "+819012345678", when, "initial", "initial")
        {
            RecordingReady = kind != "unready",
            Segments = owner == Id ? [segment] : [],
        };
        await records.Update<CallRecord>("call", Id, _ => call, ct);
        if (owner != Id)
        {
            await records.Update<CallRecord>("call", owner, _ => call with { Id = owner, Segments = [segment] }, ct);
        }

        var wav = "RIFFtest"u8.ToArray();
        await audio.Put(segment.PlaybackKey(owner), wav, ct);
        if (segment.PlaybackRevision is not null)
        {
            await audio.Put(legacy.PlaybackKey(owner), "RIFF-old"u8.ToArray(), ct);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/calls/{Id}/recordings/{segment.Id}");
        if (role is not null)
        {
            request.Headers.Add("X-Test-Role", role);
        }

        using var response = await http.SendAsync(request, ct);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            Assert.Equal("audio/wav", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(wav, await response.Content.ReadAsByteArrayAsync(ct));
        }
    }

    /// <summary>
    /// 同じ着信に二人が応答した場合に一人だけが音声を受け、切断後に AI と録音を続けられることを検証します。
    /// </summary>
    /// <param name="record">その着信で録音するかどうか。</param>
    /// <param name="ntt">NTT の電話発信を無効にしてブラウザーだけで転送する場合は真。</param>
    /// <param name="interrupted">録音が途中で中断され、終話後に端末から回収する場合は真。</param>
    /// <returns>模擬電話とブラウザーを同じ着信に接続して検証するタスク。</returns>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public async Task BrowserTransferAcceptsOneOperatorAndReturnsToAiOnDisconnect(bool record, bool ntt, bool interrupted)
    {
        const string tenant = "00000000-0000-0000-0000-000000000001";
        const string first = "00000000-0000-0000-0000-000000000002";
        const string second = "00000000-0000-0000-0000-000000000003";
        using var app = new PhoneFactory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var settings = app.Services.GetRequiredService<SettingsService>();
        var input = Publication.Initial.Settings with
        {
            Record = record,
            Departments = [new("sales", "営業", "見積もり対応", ["見積もり"], string.Empty, true, true, [$"{tenant}/{first}", $"{tenant}/{second}"])],
        };
        var publication = await settings.Publish(input, "initial", ct);
        using var a = await OpenHub(first);
        using var b = await OpenHub(second);
        await SendText(a, """{"type":1,"invocationId":"ready","target":"SetWaiting","arguments":[true]}""" + '\u001e', ct);
        await SendText(b, """{"type":1,"invocationId":"ready","target":"SetWaiting","arguments":[true]}""" + '\u001e', ct);
        Assert.Equal("sales", (await ReadHub(a, "invocationId", "ready")).GetProperty("result")[0].GetString());
        Assert.Equal("sales", (await ReadHub(b, "invocationId", "ready")).GetProperty("result")[0].GetString());

        var calls = app.Services.GetRequiredService<Calls>();
        var call = ntt ? "NTabc" : Id;
        app.Services.GetRequiredService<PhoneOptions>().NttCpaasTransferEnabled = false;
        await calls.Start(call, "+819012345678", publication, ct);
        using var media = ntt ? await OpenNttTestMedia(app, call, ct) : null;
        using var twilio = ntt ? null : await OpenMedia(app, await InitialToken(app, ct), ct);
        var liveConnection = await StartAzureLive(app, ct);
        await Delegate("list", "list_departments", """{"purpose":"見積もり"}""");
        await Delegate("transfer", "request_transfer", """{"departmentId":"sales","confirmed":true,"purpose":"見積もり"}""");
        Assert.Contains("少々お待ちください", (await liveConnection.Receive("session.instructions.append", ct)).Text("instructions"));
        var invite = (await ReadHub(a, "target", "Incoming")).GetProperty("arguments")[0].Text("id");
        Assert.Equal(invite, (await ReadHub(b, "target", "Incoming")).GetProperty("arguments")[0].Text("id"));

        var invocation = JsonSerializer.Serialize(new { type = 1, invocationId = "answer", target = "Accept", arguments = new[] { invite } }) + '\u001e';
        await Task.WhenAll(SendText(a, invocation, ct), SendText(b, invocation, ct));
        var answerA = (await ReadHub(a, "invocationId", "answer")).GetProperty("result");
        var answerB = (await ReadHub(b, "invocationId", "answer")).GetProperty("result");
        Assert.NotEqual(answerA.ValueKind, answerB.ValueKind);
        var winner = answerA.ValueKind == JsonValueKind.String ? first : second;
        var ticket = (answerA.ValueKind == JsonValueKind.String ? answerA : answerB).GetString();
        Assert.NotNull(ticket);

        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Phone.Viewer");
        client.DefaultRequestHeaders.Add("X-Phone-Admin", "1");
        client.DefaultRequestHeaders.Add("X-Test-User", tenant);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/operator/preflight", null, ct)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Test-User");
        client.DefaultRequestHeaders.Add("X-Test-User", winner);
        var check = await client.PostAsync("/operator/preflight", null, ct);
        check.EnsureSuccessStatusCode();
        var diagnostic = await check.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(ntt ? "ntt" : "twilio", diagnostic.Text("provider"));
        Assert.NotEmpty(diagnostic.Text("token"));
        Assert.False(diagnostic.TryGetProperty("ticket", out _));
        Assert.Equal(0, app.Updates.Count);
        var response = await client.PostAsJsonAsync("/operator/token/" + invite, new { ticket }, ct);
        response.EnsureSuccessStatusCode();
        var access = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(record, access.GetProperty("record").GetBoolean());
        Assert.Equal(ntt ? "ntt" : "twilio", access.Text("provider"));
        Assert.NotEmpty(access.Text("token"));
        (await client.PostAsJsonAsync("/operator/ready/" + invite, new { ticket }, ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/operator/ready/" + invite, new { ticket }, ct)).StatusCode);
        while ((await calls.Get(call, ct))!.Transfers.Last().WebIdentity == null)
        {
            await Task.Delay(20, ct);
        }

        var identity = OperatorDesk.Address(ticket);
        Assert.Equal(identity, (await calls.Get(call, ct))!.Transfers.Last().WebIdentity);
        if (!ntt)
        {
            while (string.IsNullOrEmpty(app.Updates.Twiml))
            {
                await Task.Delay(20, ct);
            }

            Assert.Contains("<Client", app.Updates.Twiml);
            Assert.Contains(identity, app.Updates.Twiml);
            Assert.DoesNotContain("<Number", app.Updates.Twiml);
            var tools = app.Services.GetRequiredService<CallTools>();
            await tools.Answered(call, invite, ct);
            var path = $"/operator/record/{call}/{invite}/";

            // 通常終了は旧クライアントの PCM、再送は Chromium で生成した左右別の Opus を使う。
            byte[] payload = interrupted ? await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "stereo-tones.opusbin"), ct) : [1, 2, 3, 4];
            using var bytes = new ByteArrayContent(payload);
            if (interrupted)
            {
                bytes.Headers.Add("X-Phone-Recording", "opus-v1");
                using var invalid = new ByteArrayContent(payload[..^4]);
                invalid.Headers.Add("X-Phone-Recording", "opus-v1");
                Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(path + "0", invalid, ct)).StatusCode);
            }

            if (record)
            {
                Assert.Equal(425, (int)(await client.PostAsync(path + "0?checkpoint=1", bytes, ct)).StatusCode);
            }

            if (!interrupted)
            {
                var sent = await client.PostAsync(path + "0", bytes, ct);
                Assert.Equal(record ? HttpStatusCode.OK : HttpStatusCode.Forbidden, sent.StatusCode);
            }

            if (record)
            {
                if (!interrupted)
                {
                    using var final = new ByteArrayContent([]);
                    (await client.PostAsync(path + "1", final, ct)).EnsureSuccessStatusCode();
                }

                (await client.PostAsync($"/operator/hangup/{call}/{invite}", null, ct)).EnsureSuccessStatusCode();
            }

            var updated = await tools.Complete(call, invite, "completed", ct);
            Assert.Equal(record ? "transferred" : "starting", updated.Status);
            if (interrupted)
            {
                // 終了印が届かなかった場合の 30 秒の待機期間を進める。
                await calls.Update(call, old => old with { Ended = old.Ended!.Value.AddSeconds(-31) }, ct);
                (await client.PostAsync(path + "0?checkpoint=1", bytes, ct)).EnsureSuccessStatusCode();
                (await client.PostAsync(path + "0?checkpoint=1", bytes, ct)).EnsureSuccessStatusCode();
            }

            if (record)
            {
                await app.Services.GetRequiredService<RecordingRecovery>().Recover(call, ct);
                var segment = (await calls.Get(call, ct))!.Segments.Single(s => s.Id == invite);
                Assert.Equal("missing", segment.TranscriptionStatus);
                Assert.True(segment.Available);
                var playback = $"/api/calls/{call}/recordings/{invite}";
                using var download = await client.GetAsync(playback + "?download=true", ct);
                download.EnsureSuccessStatusCode();
                Assert.Equal("audio/ogg", download.Content.Headers.ContentType?.MediaType);
                Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
                Assert.EndsWith($"-operator-{invite}.opus", download.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
                var opus = await download.Content.ReadAsByteArrayAsync(ct);
                Assert.True(opus.AsSpan().StartsWith("OggS"u8));
                Assert.True(opus.AsSpan(28).StartsWith("OpusHead"u8));
                Assert.Equal(2, opus[37]);
                var wav = await client.GetByteArrayAsync(playback, ct);
                Assert.Equal(16000, BitConverter.ToInt32(wav, 24));
                if (interrupted)
                {
                    Assert.Equal(payload, await app.Services.GetRequiredService<IAudioStore>().Get($"{call}/{invite}/0-checkpoint-{RecordingOpus.Marker + 3200}.opusbin", ct));
                    Assert.Equal(44 + (3200 * 4), wav.Length);
                    using var seek = new HttpRequestMessage(HttpMethod.Get, playback);
                    seek.Headers.Range = new(100, 199);
                    using var range = await client.SendAsync(seek, ct);
                    Assert.Equal(HttpStatusCode.PartialContent, range.StatusCode);
                    Assert.Equal(wav[100..200], await range.Content.ReadAsByteArrayAsync(ct));
                    var keys = await app.Services.GetRequiredService<IAudioStore>().List($"{call}/{invite}/", ct).ToArrayAsync(ct);
                    Assert.Equal($"{call}/{invite}/0-checkpoint-{RecordingOpus.Marker + 3200}.opusbin", Assert.Single(keys));
                    Assert.Equal(2, BitConverter.ToInt16(wav, 22));

                    // 左 440 Hz、右 1000 Hz。圧縮による振幅の変化を許容して主成分を確認する。
                    double Power(int channel, int frequency)
                    {
                        double real = 0, imaginary = 0;
                        for (var i = 320; i < 3200; i++)
                        {
                            var sample = BitConverter.ToInt16(wav, 44 + (4 * i) + (channel * 2));
                            var angle = 2 * Math.PI * frequency * i / 16000;
                            real += sample * Math.Cos(angle);
                            imaginary += sample * Math.Sin(angle);
                        }

                        return (real * real) + (imaginary * imaginary);
                    }

                    Assert.True(Power(0, 440) > 100 * Power(0, 1000));
                    Assert.True(Power(1, 1000) > 100 * Power(1, 440));

                    await calls.Update(
                        call,
                        old => old with
                        {
                            AnalysisState = "done",
                            ReviewId = "stale",
                            MailState = "accepted",
                            MailOperation = "sent",
                        },
                        ct);
                    var encoded = RecordingOpus.Encode(new byte[40000], new byte[40000]);
                    var expected = RecordingOpus.Decode(encoded, 80000);
                    using var full = new ByteArrayContent(encoded);
                    full.Headers.Add("X-Phone-Recording", "opus-v1");
                    (await client.PostAsync(path + "0", full, ct)).EnsureSuccessStatusCode();
                    var pending = (await calls.Get(call, ct))!;
                    Assert.False(pending.RecordingReady);
                    Assert.Equal("pending", pending.AnalysisState);
                    Assert.Null(pending.ReviewId);
                    Assert.Equal("accepted", pending.MailState);
                    Assert.Equal("sent", pending.MailOperation);
                    Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(path + "0?checkpoint=1", bytes, ct)).StatusCode);
                    await app.Services.GetRequiredService<RecordingRecovery>().Recover(call, ct);
                    var finalSegment = (await calls.Get(call, ct))!.Segments.Single(s => s.Id == invite);
                    Assert.NotEqual(segment.PlaybackRevision, finalSegment.PlaybackRevision);
                    var complete = await client.GetByteArrayAsync(playback, ct);
                    Assert.Equal(expected, complete[44..]);

                    // 同一連番の書き込みが重なった場合も、復元元は常に確定版。
                    var race = await Task.WhenAll(client.PostAsync(path + "1?checkpoint=1", bytes, ct), client.PostAsync(path + "1", full, ct));
                    Assert.True(race[0].StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict);
                    race[1].EnsureSuccessStatusCode();
                    await app.Services.GetRequiredService<RecordingRecovery>().Recover(call, ct);
                    var audio = await client.GetByteArrayAsync(playback, ct);
                    Assert.Equal(expected, audio[(44 + 320000)..]);
                }
                else
                {
                    Assert.Equal(payload, wav[44..]);
                }
            }
        }

        async Task<WebSocket> OpenHub(string user)
        {
            var wire = await OpenBrowser(user, "/operator/hub");
            await SendText(wire, """{"protocol":"json","version":1}""" + '\u001e', ct);
            return wire;
        }

        Task<WebSocket> OpenBrowser(string user, string path)
        {
            var client = app.Server.CreateWebSocketClient();
            client.ConfigureRequest = request =>
            {
                request.Headers["Origin"] = "http://localhost";
                request.Headers["X-Test-Role"] = "Phone.Viewer";
                request.Headers["X-Test-User"] = user;
            };
            return client.ConnectAsync(new Uri("ws://localhost" + path), ct);
        }

        async Task<JsonElement> ReadHub(WebSocket wire, string field, string value)
        {
            var buffer = new byte[4096];
            while (true)
            {
                var message = await wire.ReceiveAsync(buffer.AsMemory(), ct);
                Assert.Equal(WebSocketMessageType.Text, message.MessageType);
                foreach (var json in Encoding.UTF8.GetString(buffer, 0, message.Count).Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
                {
                    var item = Element(json);
                    if (item.Text(field) == value)
                    {
                        return item;
                    }
                }
            }
        }

        async Task Delegate(string id, string name, string arguments)
        {
            var item = new { type = "function_call", status = "completed", name, call_id = id, arguments };
            await liveConnection.Send(new { type = "response.event", delegation_id = id, @event = new { type = "response.output_item.done", item } }, ct);
            await liveConnection.Send(new { type = "response.event", delegation_id = id, @event = new { type = "response.completed" } }, ct);
        }
    }

    /// <summary>顧客履歴は表記違いを含め、先頭だけ一致する別番号を除きます。</summary>
    /// <returns>発信元を指定した履歴検索を待つタスク。</returns>
    [Fact]
    public async Task CustomerHistoryMatchesNormalizedNumbers()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var ct = TestContext.Token;
        var records = app.Services.GetRequiredService<IRecords>();
        foreach (var number in new[] { "+81312345678", "81312345678", "0312345678", "03 (1234) 5678", "+813123456789", "anonymous" })
        {
            var id = Guid.NewGuid().ToString("N");
            await records.Update<CallRecord>("call", id, _ => new(id, number, DateTimeOffset.UtcNow, "v1", "v1"), ct);
        }

        http.DefaultRequestHeaders.Add("X-Test-Role", "Phone.Viewer");
        var found = await http.GetFromJsonAsync<JsonElement>("/api/calls?customerNumber=%2B81312345678", ct);
        Assert.Equal(4, found.GetProperty("total").GetInt32());
        var domestic = await http.GetFromJsonAsync<JsonElement>("/api/calls?number=03-1234-5678", ct);
        Assert.Equal(4, domestic.GetProperty("total").GetInt32());
        var partial = await http.GetFromJsonAsync<JsonElement>("/api/calls?number=%2B81312345678", ct);
        Assert.Equal(2, partial.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/api/calls?customerNumber=anonymous", ct)).StatusCode);
    }

    /// <summary>文字起こしと要約を横断して検索し、監査に機密情報が残らないことを確認します。</summary>
    /// <returns>認証済みの管理 API を使うテスト。</returns>
    [Fact]
    public async Task SearchAndAudit()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var ct = TestContext.Token;
        var now = DateTimeOffset.UtcNow;
        var call = new CallRecord(Id, "+815000000104", now, "v1", "v1")
        {
            Transcripts = [new("s", "caller", now, now, "ＡＢＣの納期は？")],
            Assessment = new("低", "通常", "確認", "見積依頼", "顧客", "不要"),
        };
        await app.Services.GetRequiredService<IRecords>().Update<CallRecord>("call", Id, _ => call, ct);
        http.DefaultRequestHeaders.Add("X-Test-Role", "Phone.Viewer");
        http.DefaultRequestHeaders.Add("X-Test-User", "viewer-id");
        var found = await http.GetFromJsonAsync<JsonElement>("/api/calls?q=abc%20見積", ct);
        Assert.Equal(1, found.GetProperty("total").GetInt32());
        var missing = await http.GetFromJsonAsync<JsonElement>("/api/calls?q=納期%20返品", ct);
        Assert.Equal(0, missing.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/calls/" + Id, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/audit", ct)).StatusCode);
        http.DefaultRequestHeaders.Remove("X-Test-Role");
        http.DefaultRequestHeaders.Add("X-Test-Role", "Phone.Editor");
        var entries = await http.GetFromJsonAsync<AuditEntry[]>("/api/audit", ct);
        Assert.NotNull(entries);
        Assert.Equal(403, entries[0].Status);
        Assert.Equal(Id, entries[1].Target);
        Assert.Equal("viewer-id", entries[1].ActorId);
        Assert.Equal("History", entries[2].Action);
        Assert.Null(entries[2].Target);
        var older = await http.GetFromJsonAsync<AuditEntry[]>("/api/audit?before=" + entries[1].Id, ct);
        Assert.Equal(entries[2..], older);
    }

    /// <summary>設定の値を記録せず、変更された項目と公開版を監査できることを確認します。</summary>
    /// <returns>初回公開と競合時の監査を検証するタスク。</returns>
    [Fact]
    public async Task AuditPublication()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        http.DefaultRequestHeaders.Add("X-Test-Role", "Phone.Editor");
        http.DefaultRequestHeaders.Add("X-Phone-Admin", "1");
        var ct = TestContext.Token;
        var body = new
        {
            expected = "initial",
            settings = Publication.Initial.Settings with { KnowledgeCsv = "id,category,question,answer,keywords\n1,受付,何時から？,9時から,時間\n" },
        };
        var published = await http.PutAsJsonAsync("/api/settings", body, ct);
        published.EnsureSuccessStatusCode();
        var result = await published.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PutAsJsonAsync("/api/settings", body, ct)).StatusCode);
        var entries = await http.GetFromJsonAsync<AuditEntry[]>("/api/audit", ct);
        Assert.NotNull(entries);
        Assert.Equal(409, entries[0].Status);
        Assert.Empty(entries[0].Changes);
        Assert.Equal(result.GetProperty("id").GetString(), entries[1].Target);
        Assert.Equal("knowledgeCsv", Assert.Single(entries[1].Changes));
    }

    /// <summary>番号制限を先に適用し、許可した番号だけに休業案内を返します。</summary>
    /// <returns>署名付きの模擬着信と集計を確認するタスク。</returns>
    [Fact]
    public async Task ReceptionRulesAndDashboard()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var ct = TestContext.Token;
        var service = app.Services.GetRequiredService<SettingsService>();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var rule = Publication.Initial.Settings with
        {
            AllowedNumbers = ["090-1234-5678"],
            Closures = [new(today.AddDays(-1), today.AddDays(1), "臨時休業です。")],
        };
        await Assert.ThrowsAsync<FormatException>(() => service.Publish(rule with { BlockedNumbers = ["+819012345678"] }, "initial", ct));
        await Assert.ThrowsAsync<FormatException>(() => service.Publish(rule with { Closures = [.. rule.Closures, new(today, today, string.Empty)] }, "initial", ct));
        await service.Publish(rule, "initial", ct);
        async Task<string> Incoming(string id, string from)
        {
            using var response = await SignedPost(http, "/twilio/incoming", new()
            {
                ["CallSid"] = id,
                ["AccountSid"] = PhoneFactory.Account,
                ["From"] = from,
                ["To"] = PhoneFactory.Number,
            });
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(ct);
        }

        Assert.Contains("<Reject", await Incoming(Id, "anonymous"));
        var holiday = await Incoming("CA" + Guid.NewGuid().ToString("N"), "+819012345678");
        Assert.Contains("臨時休業です。", holiday);
        Assert.DoesNotContain("<Connect", holiday);
        http.DefaultRequestHeaders.Add("X-Test-Role", "Phone.Viewer");
        var days = await http.GetFromJsonAsync<DailyCalls[]>("/api/dashboard", ct);
        Assert.Equal(30, days!.Length);
        Assert.Equal(2, days.Sum(day => day.Total));
        Assert.Equal(1, days.Sum(day => day.Blocked));
        Assert.Equal(1, days.Sum(day => day.Closed));
        Assert.Equal(0, days.Sum(day => day.Handled));
    }

    /// <summary>NTT の国番号付き着信は国内表記と照合し、拒否の再通知でも重複応答しません。</summary>
    /// <returns>模擬 API の呼び出しを確認するタスク。</returns>
    [Fact]
    public async Task NttRejectsBeforeAnswer()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var options = app.Services.GetRequiredService<PhoneOptions>();
        ConfigureNtt(options);
        options.TwilioAccountSid = string.Empty;
        var settings = Publication.Initial.Settings with { BlockedNumbers = ["09012345678"] };
        await app.Services.GetRequiredService<SettingsService>().Publish(settings, "initial", TestContext.Token);
        http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("phone:secret")));
        var properties = new { call = new { id = "abc", to = PhoneFactory.Number, from = "819012345678" } };
        for (var i = 0; i < 2; i++)
        {
            using var response = await http.PostAsJsonAsync("/ntt/events", new { type = "CALL_RECEIVED", callId = "abc", properties }, TestContext.Token);
            response.EnsureSuccessStatusCode();
        }

        Assert.Equal("hangup", Assert.Single(app.Ntt.Actions));
    }

    /// <summary>テスト権限は開発環境のローカル接続で既定で有効になり、設定で無効にできます。</summary>
    /// <param name="environment">起動時の環境名。</param>
    /// <param name="enabled">テスト管理者の設定。</param>
    /// <param name="remote">接続元アドレス。</param>
    /// <param name="allowed">編集権限の期待値。</param>
    /// <returns>管理 API の認可を確認するタスク。</returns>
    [Theory]
    [InlineData("Development", null, "127.0.0.1", true)]
    [InlineData("Production", null, "127.0.0.1", false)]
    [InlineData("Development", false, "::1", false)]
    [InlineData("Development", true, "192.0.2.1", false)]
    [InlineData("Production", true, "127.0.0.1", false)]
    public async Task LocalAdminDefaultsToDevelopmentOnly(string environment, bool? enabled, string remote, bool allowed)
    {
        using var factory = new WebApplicationFactory<Program>();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment).UseSetting("Phone:LaunchVite", "false");
            if (enabled.HasValue)
            {
                builder.UseSetting("Phone:LocalTestAdmin", enabled.Value.ToString());
            }
        });
        var response = await app.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
            context.Request.Host = new("localhost");
            context.Request.Method = "GET";
            context.Request.Path = "/api/identity";
        });
        Assert.Equal(allowed ? 200 : 401, response.Response.StatusCode);
        Assert.Equal(allowed, response.User.IsInRole("Phone.Viewer"));
        Assert.Equal(allowed, response.User.IsInRole("Phone.Editor"));
        var desk = app.Services.GetRequiredService<OperatorDesk>();
        var department = new Department("sales", "営業", "営業担当", [], string.Empty, true, true);
        Assert.Empty(desk.Members(department with { Enabled = false }));
        Assert.Empty(desk.Members(null));
        if (allowed)
        {
            Assert.Equal(OperatorDesk.Identity(response.User), Assert.Single(desk.Members(department)));
            Assert.Null(department.Operators);
        }
        else
        {
            Assert.Null(OperatorDesk.Identity(response.User));
        }

        if (environment != "Development" || enabled == false)
        {
            Assert.Empty(desk.Members(department));
        }
    }

    /// <summary>発行後は未認証でも React を読み込めますが、管理 API は認証を要求します。</summary>
    /// <returns>本番環境の配信と認可を確認するタスク。</returns>
    [Fact]
    public async Task ProductionServesSignInPageWithoutGrantingApiAccess()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "index.html"), "<html>React</html>");
            using var factory = new WebApplicationFactory<Program>();
            using var app = factory.WithWebHostBuilder(builder =>
                builder.UseEnvironment("Production").UseWebRoot(root.FullName).UseSetting("Phone:LaunchVite", "false"));
            using var client = app.CreateClient();
            using var page = await client.GetAsync("/index.html");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.True(page.Headers.CacheControl?.NoStore);
            Assert.Equal("<html>React</html>", await page.Content.ReadAsStringAsync());
            using var identity = await client.GetAsync("/api/identity");
            Assert.Equal(HttpStatusCode.Unauthorized, identity.StatusCode);
        }
        finally
        {
            root.Delete(true);
        }
    }

    /// <summary>電話キーが両方空なら、権限を持つ利用者も受電待機に接続できません。</summary>
    /// <returns>テストモードの切り替えと受電経路を確認するタスク。</returns>
    [Fact]
    public async Task ConsoleModeDisablesReception()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var options = app.Services.GetRequiredService<PhoneOptions>();
        Assert.False(options.ConsoleMode);
        options.TwilioAuthToken = " ";
        Assert.True(options.ConsoleMode);
        Assert.False(app.Services.GetRequiredService<Telephony>().Configured);
        Assert.False(app.Services.GetRequiredService<NttCpaas>().Enabled);
        using var response = await http.PostAsync("/operator/hub/negotiate", null, TestContext.Token);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        options.NttCpaasApiKey = "test";
        Assert.False(options.ConsoleMode);
    }

    /// <summary>設定がそろった事業者だけで受電し、両方ある場合は既存の Twilio を優先します。</summary>
    [Fact]
    public void NttSelectionRequiresCompleteSettings()
    {
        using var app = new PhoneFactory();
        var options = app.Services.GetRequiredService<PhoneOptions>();
        var ntt = app.Services.GetRequiredService<NttCpaas>();
        ConfigureNtt(options);
        Assert.False(ntt.Enabled);
        options.TwilioAuthToken = string.Empty;
        Assert.True(ntt.Enabled);
        options.NttCpaasApiKey = string.Empty;
        Assert.False(ntt.Enabled);
    }

    /// <summary>公開前の着信は受付不可の案内を流して切断し、AI へ接続しません。</summary>
    /// <returns>案内と切断の要求を確認するタスク。</returns>
    [Fact]
    public async Task NttHangsUpBeforeFirstPublication()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var options = app.Services.GetRequiredService<PhoneOptions>();
        ConfigureNtt(options);
        options.TwilioAccountSid = string.Empty;
        http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("phone:secret")));
        foreach (var type in new[] { "CALL_RECEIVED", "CALL_ESTABLISHED", "SAY_FINISHED", "CALL_FINISHED" })
        {
            var properties = new { call = new { id = "abc", to = PhoneFactory.Number }, playedCompletely = true };
            using var response = await http.PostAsJsonAsync("/ntt/events", new { type, callId = "abc", properties }, TestContext.Token);
            response.EnsureSuccessStatusCode();
            if (type == "CALL_ESTABLISHED")
            {
                Assert.Equal("現在お電話に応答できません。", app.Ntt.Body.Text("text"));
            }
        }

        Assert.Equal(new[] { "answer", "say", "hangup" }, app.Ntt.Actions);
        var call = await app.Services.GetRequiredService<Calls>().Get("NTabc", TestContext.Token);
        Assert.Equal("unavailable", call?.Status);
        Assert.NotNull(call?.Ended);
    }

    /// <summary>NTT の転送履歴を本人の設定に照合し、発信者と転送元を混同しません。</summary>
    /// <param name="history">通知された転送履歴。</param>
    /// <param name="expected">一意に特定できた場合の本人の氏名。</param>
    /// <returns>着信と再送を処理するタスク。</returns>
    [Theory]
    [InlineData("""[{"number":"819012345678","reason":"unconditional"}]""", "田中")]
    [InlineData("""[{"number":"09012345678"},{"number":"+819012345678"}]""", "田中")]
    [InlineData("""[{"number":"81399999999"},{"number":"+819012345678"}]""", "田中")]
    [InlineData("""[{"number":"819012345678"},{"number":"818012345678"}]""", null)]
    [InlineData("""[{"number":"anonymous"}]""", null)]
    [InlineData("""[{"number":"817012345678"}]""", null)]
    [InlineData("null", null)]
    public async Task NttForwardingHistory(string history, string? expected)
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var ct = TestContext.Token;
        var options = app.Services.GetRequiredService<PhoneOptions>();
        ConfigureNtt(options);
        options.TwilioAccountSid = string.Empty;
        var settings = Publication.Initial.Settings with
        {
            People =
            [
                new("田中", "09012345678", "a@example.com", string.Empty, string.Empty),
                new("鈴木", "08012345678", "b@example.com", string.Empty, string.Empty),
                new("佐藤", "07012345678", "c@example.com", string.Empty, string.Empty, Enabled: false),
            ],
        };
        await app.Services.GetRequiredService<SettingsService>().Publish(settings, "initial", ct);
        http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("phone:secret")));
        var incoming = new { id = "abc", to = PhoneFactory.Number, from = "818012345678" };
        foreach (var data in new[] { history, """[{"number":"818012345678"}]""" })
        {
            var properties = new { call = incoming, forwardedFrom = JsonSerializer.Deserialize<JsonElement>(data) };
            using var response = await http.PostAsJsonAsync("/ntt/events", new { type = "CALL_RECEIVED", callId = "abc", properties }, ct);
            response.EnsureSuccessStatusCode();
        }

        var call = await app.Services.GetRequiredService<Calls>().Get("NTabc", ct);
        Assert.NotNull(call);
        Assert.Equal(incoming.from, call.From);
        Assert.Equal(expected, call.PersonName);
        Assert.Equal(expected is null ? null : "pending", call.MailState);
        Assert.Null(call.Assessment);
        if (expected != null)
        {
            Assert.Equal("+819012345678", call.ForwardedFrom);
        }

        Assert.Equal("answer", Assert.Single(app.Ntt.Actions));
    }

    /// <summary>NTT の再送を含む通知から音声の往復まで模擬し、API キーの送り先と音声接続の照合を確認します。</summary>
    /// <returns>模擬通話が終了するまでのタスク。</returns>
    [Fact]
    public async Task NttAnswersOnceAndStreamsBinaryAudio()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var options = app.Services.GetRequiredService<PhoneOptions>();
        ConfigureNtt(options);
        options.TwilioAccountSid = string.Empty;
        await app.Services.GetRequiredService<SettingsService>().Publish(Publication.Initial.Settings, "initial", ct);
        Task<HttpResponseMessage> Notify(string type, string number = "81311112222") =>
            http.PostAsJsonAsync(
                "/ntt/events",
                new
                {
                    type,
                    callId = "abc",
                    properties = new { call = new { id = "abc", to = number, from = "819000000000" }, playedCompletely = true },
                },
                ct);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Notify("CALL_RECEIVED")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("phone:secret")));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Notify("CALL_RECEIVED", "0")).StatusCode);
        foreach (var type in new[] { "CALL_RECEIVED", "CALL_ESTABLISHED", "SAY_FINISHED" })
        {
            (await Notify(type)).EnsureSuccessStatusCode();
            (await Notify(type)).EnsureSuccessStatusCode();
        }

        Assert.Equal(new[] { "answer", "say", "connect" }, app.Ntt.Actions);
        Assert.Equal(new NttLink("room", "media", "1"), (await app.Services.GetRequiredService<Calls>().Get("NTabc", ct))!.Ntt);
        var data = app.Ntt.Body.GetProperty("callRequest").GetProperty("customData");
        var client = app.Server.CreateWebSocketClient();
        var uri = new Uri("ws://localhost/ntt/media");
        async Task<WebSocket> Open(string token)
        {
            var socket = await client.ConnectAsync(uri, ct);
            var hello = new Dictionary<string, string>
            {
                ["event"] = "websocket:connected",
                ["content-type"] = "audio/l16;rate=8000",
                ["token"] = token,
                ["historyId"] = data.Text("historyId"),
                ["generation"] = data.Text("generation"),
                ["attemptId"] = data.Text("attemptId"),
            };
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(hello).AsMemory(), WebSocketMessageType.Text, true, ct);
            return socket;
        }

        var buffer = new byte[320];
        using var rejected = await Open("invalid");
        Assert.Equal(WebSocketMessageType.Close, (await rejected.ReceiveAsync(buffer.AsMemory(), ct)).MessageType);
        Assert.False(app.AzureLive.Connections.Reader.TryRead(out _));
        using var media = await Open(data.Text("token"));
        var liveConnection = await StartAzureLive(app, ct);
        await liveConnection.Send(new { type = "session.output_audio.delta", delta = Convert.ToBase64String(new byte[160]) }, ct);
        var frame = await media.ReceiveAsync(buffer.AsMemory(), ct);
        Assert.Equal(WebSocketMessageType.Binary, frame.MessageType);
        Assert.Equal(320, frame.Count);

        // 発話判定に必要な連続フレームを送り、直後の AI 音声が回線に届くことを確認します。
        await media.SendAsync(buffer.AsMemory(), WebSocketMessageType.Binary, true, ct);
        await media.SendAsync(buffer.AsMemory(), WebSocketMessageType.Binary, true, ct);
        var input = await liveConnection.Receive("session.input_audio.append", ct);
        Assert.Equal(new byte[160], Convert.FromBase64String(input.Text("audio")));
        await liveConnection.Receive("session.input_audio.append", ct);
        await liveConnection.Send(new { type = "session.output_audio.delta", delta = input.Text("audio") }, ct);
        var reply = new byte[320];
        Assert.Equal(320, (await media.ReceiveAsync(reply.AsMemory(), ct)).Count);
        Assert.Equal(buffer, reply);
        await EndNttMedia(media, liveConnection, ct);
    }

    private static async Task EndNttMedia(WebSocket media, Connection? live, CancellationToken ct)
    {
        await media.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", ct);
        if (live != null)
        {
            await live.Receive("session.close", ct);
            await live.Send(new { type = "session.closed" }, ct);
        }

        // 中継は録音と区間終了の保存後に Close を返すため、一時ストアを破棄する前に受け取ります。
        var frame = new byte[320];
        while ((await media.ReceiveAsync(frame.AsMemory(), ct)).MessageType != WebSocketMessageType.Close)
        {
            // 切断前に送信済みの音声を読み切ります。
        }
    }

    private static Task SendText(WebSocket socket, string text, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, true, ct).AsTask();

    private static void ConfigureNtt(PhoneOptions options)
    {
        options.NttCpaasBaseUrl = "https://ntt.test";
        options.NttCpaasApiKey = "key";
        options.NttCpaasWebhookSecret = "secret";
        options.NttCpaasWebsocketEndpointConfigId = "endpoint";
        options.NttCpaasNumber = "03-1111-2222";
    }

    private static async Task<JsonSocket> OpenMedia(PhoneFactory app, string token, CancellationToken ct)
    {
        var client = app.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers["X-Twilio-Signature"] = Signature("/twilio/media", []);
        var twilio = new JsonSocket(await client.ConnectAsync(new Uri("ws://localhost/twilio/media"), ct));
        await twilio.Send(
            new
            {
                @event = "start",
                start = new
                {
                    streamSid = "MZtest",
                    accountSid = PhoneFactory.Account,
                    callSid = Id,
                    mediaFormat = new { encoding = "audio/x-mulaw", sampleRate = 8000, channels = 1 },
                    customParameters = new { token = token },
                },
            },
            ct);
        return twilio;
    }

    private static async Task<Connection> StartAzureLive(PhoneFactory app, CancellationToken ct)
    {
        var liveConnection = await app.AzureLive.Connections.Reader.ReadAsync(ct);
        await liveConnection.Send(new { type = "session.started", session = new { audio = new { format = new { type = "audio/pcmu", rate = 8000 } } } }, ct);
        return liveConnection;
    }

    private static async Task EndMedia(JsonSocket twilio, Connection liveConnection, CancellationToken ct)
    {
        await twilio.Send(new { @event = "stop" }, ct);
        _ = await liveConnection.Receive("session.close", ct);
        await liveConnection.Send(new { type = "session.closed" }, ct);
        Assert.Null(await twilio.Receive(ct));
    }

    private static async Task<Calls> StartTransfer(PhoneFactory app, CancellationToken ct)
    {
        var calls = app.Services.GetRequiredService<Calls>();
        var publication = await app.Services.GetRequiredService<SettingsService>().Publish(Publication.Initial.Settings, "initial", ct);
        await calls.Start(Id, "+819012345678", publication, ct);
        await calls.Update(
            Id,
            old => old with
            {
                Status = "transferring",
                Transfers = [new("attempt", "d", "t", "sales", "営業", "+81312345678", "見積もり", DateTimeOffset.UtcNow, "dialing")],
            },
            ct);
        return calls;
    }

    private static JsonElement Element(string raw)
    {
        using var parsed = JsonDocument.Parse(raw);
        return parsed.RootElement.Clone();
    }

    private static string Signature(string path, Dictionary<string, string> values) =>
        Convert.ToBase64String(HMACSHA1.HashData(
            Encoding.ASCII.GetBytes(PhoneFactory.Token),
            Encoding.UTF8.GetBytes("https://example.test" + path +
                string.Concat(values.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + pair.Value)))));

    private static Task<HttpResponseMessage> SignedPost(HttpClient http, string path, Dictionary<string, string> form)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Twilio-Signature", Signature(path, form));
        return http.SendAsync(request);
    }

    private sealed class ScenarioTransport : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var text = """{"score":79,"callback":false,"promise":false,"highRisk":false,"reason":"確認不足","missing":[]}""";
            var result = new { output = new[] { new { type = "message", content = new[] { new { type = "output_text", text } } } } };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }

    private sealed class NttHandler : HttpMessageHandler
    {
        public ConferenceHandler? Conference { get; set; }

        public List<string> Actions { get; } = [];

        public JsonElement Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("App key", request.Headers.Authorization?.ToString());
            if (request.RequestUri?.AbsolutePath == "/webrtc/1/token")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { token = "test" }) };
            }

            if (Conference != null)
            {
                return await Conference.Handle(request, cancellationToken);
            }

            Assert.StartsWith("https://ntt.test/calls/1/calls/abc/", request.RequestUri!.AbsoluteUri);
            Actions.Add(request.RequestUri.Segments.Last());
            Body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (Actions.Last() == "connect")
            {
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { conference = new { id = "room" }, call = new { id = "media" } }) };
            }

            return new(HttpStatusCode.OK);
        }
    }

    private sealed class FakeUpdates : ITwilioUpdates
    {
        public Exception? Failure { get; init; }

        public int Count { get; private set; }

        public string Twiml { get; private set; } = string.Empty;

        public Task Update(string call, VoiceResponse response, CancellationToken ct)
        {
            Count++;
            Twiml = response.ToString();
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }
    }

    private sealed class PhoneFactory : WebApplicationFactory<Program>
    {
        public const string Token = "test-token";
        public const string Account = "AC00000000000000000000000000000001";
        public const string Number = "+81311112222";
        private readonly TestFiles files = new();

        public NttHandler Ntt { get; } = new();

        public FakeAzureLive AzureLive { get; } = new();

        public FakeUpdates Updates { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Phone:PublicOrigin"] = "https://example.test",
                ["Phone:TwilioAccountSid"] = Account,
                ["Phone:TwilioAuthToken"] = Token,
                ["Phone:TwilioNumber"] = Number,
            }));
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient("Twilio").ConfigurePrimaryHttpMessageHandler(() => new ParentLookup());
                services.AddHttpClient("NttCpaas").ConfigurePrimaryHttpMessageHandler(() => Ntt);
                services.RemoveAll<PhoneOptions>();
                services.AddSingleton(new PhoneOptions
                {
                    PublicOrigin = "https://example.test",
                    TwilioAccountSid = Account,
                    TwilioAuthToken = Token,
                    TwilioNumber = Number,
                    BlobEndpoint = "https://blob.test",
                    CosmosEndpoint = "https://cosmos.test",
                    TwilioWebRtcEnabled = true,
                    NttCpaasWebRtcEnabled = true,
                    TwilioApiKeySid = "SK" + new string('1', 32),
                    TwilioApiKeySecret = new string('a', 32),
                });
                services.AddSingleton<ITwilioUpdates>(Updates);
                var repository = files.Repository;
                services.RemoveAll<IRecords>();
                services.RemoveAll<IAudioStore>();
                services.RemoveAll<IAgentPublisher>();
                services.RemoveAll<ILiveConnection>();
                services.AddSingleton<IRecords>(repository);
                services.AddSingleton<IAudioStore>(repository);
                services.AddSingleton<IAgentPublisher, SettingsTests.TestPublisher>();
                services.AddSingleton<ILiveConnection>(AzureLive);
                services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, FakeAuthentication>("Test", _ => { });
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                files.Dispose();
            }
        }
    }

    private sealed class UnavailableSpeechCredential : TokenCredential
    {
        public bool Requested { get; private set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Test Speech credential is unavailable");

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Requested = true;
            return ValueTask.FromException<AccessToken>(new InvalidOperationException("Test Speech credential is unavailable"));
        }
    }

    private sealed class FakeAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers["X-Test-Role"].ToString();
            return Task.FromResult(role.Length == 0 ? AuthenticateResult.NoResult()
                : AuthenticateResult.Success(new(
                    new ClaimsPrincipal(new ClaimsIdentity(
                        [
                            new(ClaimTypes.Role, role),
                            new(ClaimTypes.Name, "Tester"),
                            new("tid", "00000000-0000-0000-0000-000000000001"),
                            new("oid", Request.Headers["X-Test-User"].ToString()),
                        ],
                        "Test")),
                    "Test")));
        }
    }

    private sealed class FakeAzureLive : ILiveConnection
    {
        public Channel<Connection> Connections { get; } = Channel.CreateUnbounded<Connection>();

        public async Task<JsonSocket> Connect(string version, Prompts prompts, CancellationToken ct)
        {
            var wire = new Connection(version) { Continuation = prompts.Continuation };
            await Connections.Writer.WriteAsync(wire, ct);
            return new(new TestSocket(wire));
        }
    }

    private sealed record Connection(string Version)
    {
        public string? Continuation { get; init; }

        public Channel<byte[]> Inbound { get; } = Channel.CreateUnbounded<byte[]>();

        public Channel<byte[]> Outbound { get; } = Channel.CreateUnbounded<byte[]>();

        public void Drop() => Inbound.Writer.TryComplete();

        public ValueTask Send(object value, CancellationToken ct) => Inbound.Writer.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(value), ct);

        public async Task<JsonElement> Receive(string type, CancellationToken ct)
        {
            while (await Outbound.Reader.WaitToReadAsync(ct))
            {
                if (Outbound.Reader.TryRead(out var bytes) && Element(Encoding.UTF8.GetString(bytes)) is var item && item.Text("type") == type)
                {
                    return item;
                }
            }

            throw new IOException("Session closed while waiting for " + type);
        }
    }

    private sealed class TestSocket(Connection wire) : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override string? SubProtocol => null;

        public override WebSocketState State => WebSocketState.Open;

        public override void Abort() => wire.Drop();

        public override void Dispose() => wire.Drop();

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!await wire.Inbound.Reader.WaitToReadAsync(cancellationToken) || !wire.Inbound.Reader.TryRead(out var bytes))
            {
                return new(0, WebSocketMessageType.Close, true);
            }

            bytes.CopyTo(buffer.AsSpan());
            return new(bytes.Length, WebSocketMessageType.Text, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            wire.Outbound.Writer.WriteAsync(buffer.ToArray(), cancellationToken).AsTask();
    }
}
