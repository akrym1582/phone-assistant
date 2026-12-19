using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>実番号へ発信せず、回線の状態照会と通知の競合を再現します。</summary>
public sealed partial class CallTests
{
    /// <summary>先着した通知を発信結果に結び付け、復帰時だけ関数の結果を一度返します。</summary>
    /// <param name="outcome">部署の応答または電話網の不通理由。</param>
    /// <returns>認証した通知、音声中継、後続処理を通すテスト。</returns>
    [Theory]
    [InlineData("BUSY")]
    [InlineData("ESTABLISHED")]
    [InlineData("NO_ANSWER")]
    [InlineData("REJECTED")]
    [InlineData("expired")]
    public async Task NttConferenceWebhook(string outcome)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var calls = app.Services.GetRequiredService<Calls>();
        var publication = await app.Services.GetRequiredService<SettingsService>().Publish(DepartmentSettings(), "initial", ct);
        await calls.Start("NTabc", "819000000000", publication, ct);
        Assert.True(app.Services.GetRequiredService<PhoneOptions>().NttCpaasTransferEnabled);
        using var media = await OpenNttTestMedia(app, "NTabc", ct);
        var live = await StartAzureLive(app, ct);
        using var handler = new ConferenceHandler();
        app.Ntt.Conference = handler;
        Assert.Equal(HttpStatusCode.Unauthorized, (await Notify("CALL_ESTABLISHED", "child")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("phone:secret")));
        await Delegate("list", "list_departments", """{"purpose":"見積もり"}""");
        var listing = (await live.Receive("response.item.create", ct)).GetProperty("item").Text("output");
        Assert.Contains("sales", listing);
        Assert.Contains("web", listing);
        Assert.DoesNotContain("self", listing);
        Assert.DoesNotContain("disabled", listing);
        await live.Receive("response.create", ct);
        await Delegate("transfer", "request_transfer", """{"departmentId":"sales","confirmed":true,"purpose":"estimate"}""");
        await handler.Dialed.Task.WaitAsync(ct);
        var answered = outcome == "ESTABLISHED";
        var type = answered ? "CALL_ESTABLISHED" : "CALL_FAILED";
        (await Notify(type, "child")).EnsureSuccessStatusCode();
        (await Notify(type, "child")).EnsureSuccessStatusCode();
        await live.Send(new { type = "session.input_transcript.delta", delta = "private" }, ct);
        await media.SendAsync(new byte[320].AsMemory(), WebSocketMessageType.Binary, true, ct);
        if (outcome == "expired")
        {
            live.Drop();
        }

        handler.Release.TrySetResult();
        if (answered)
        {
            await WaitFor("connected");
            Assert.Equal(new[] { "media" }, handler.HungUp.ToArray());
            (await Notify("CALL_FINISHED", "media")).EnsureSuccessStatusCode();
            await EndNttMedia(media, null, ct);
            Assert.Null((await calls.Get("NTabc", ct))!.Ended);
            (await Notify("CALL_FINISHED", "child")).EnsureSuccessStatusCode();
            await WaitFor("done");
            var final = (await calls.Get("NTabc", ct))!;
            Assert.Equal("transferred", final.Status);
            Assert.NotNull(final.Ended);
            Assert.Contains("abc", handler.HungUp);
            Assert.DoesNotContain("child", handler.HungUp);
            Assert.Null(final.Transfers.Single().Ntt!.Resumed);
        }
        else if (outcome == "expired")
        {
            var resumed = await StartAzureLive(app, ct);
            Assert.Contains("estimate", resumed.Continuation);
            Assert.Contains("初回の挨拶はせず", resumed.Continuation);
            await WaitFor("done");
            await resumed.Receive("session.input_audio.append", ct);
            await EndNttMedia(media, resumed, ct);
        }
        else
        {
            var result = (await live.Receive("response.item.create", ct)).GetProperty("item");
            Assert.Equal("transfer", result.Text("call_id"));
            Assert.Contains("estimate", result.Text("output"));
            await live.Receive("response.create", ct);
            await WaitFor("done");
            var current = (await calls.Get("NTabc", ct))!;
            Assert.Equal("answering", current.Status);
            var item = Assert.Single(current.Transfers);
            Assert.Equal(outcome == "BUSY" ? "busy" : outcome == "NO_ANSWER" ? "no-answer" : "rejected", item.Result);
            Assert.NotNull(item.Ntt!.Resumed);
            Assert.False(await app.Services.GetRequiredService<NttTransfers>().Claim(current.Id, item.Id, ct));
            Assert.Equal(new[] { true, false }, handler.Muted.ToArray());
            Assert.Empty(handler.HungUp);
            await EndNttMedia(media, live, ct);
        }

        var segments = (await calls.Get("NTabc", ct))!.Segments;
        Assert.Equal(answered ? 1 : 2, segments.Length);
        Assert.NotNull(segments[0].Ended);
        Assert.Equal(1, handler.Count);
        Assert.DoesNotContain((await calls.Get("NTabc", ct))!.Transcripts, t => t.Text == "private");

        Task<HttpResponseMessage> Notify(string type, string raw) => http.PostAsJsonAsync(
            "/ntt/events",
            new { type, callId = raw, properties = new { callLog = new { state = "FAILED", errorCode = new { name = outcome } } } },
            ct);

        async Task WaitFor(string phase)
        {
            while ((await calls.Get("NTabc", ct))!.Transfers.Last().Ntt!.Phase != phase)
            {
                await Task.Delay(50, ct);
            }
        }

        async Task Delegate(string id, string name, string arguments)
        {
            var item = new { type = "function_call", status = "completed", name, call_id = id, arguments };
            await live.Send(new { type = "response.event", delegation_id = id, @event = new { type = "response.output_item.done", item } }, ct);
            await live.Send(new { type = "response.event", delegation_id = id, @event = new { type = "response.completed" } }, ct);
        }
    }

    /// <summary>発信応答の消失を再現し、別インスタンスが再発信せずに参加者を特定します。</summary>
    /// <param name="result">期限時点での部署の状態または発信者の切断。</param>
    /// <returns>履歴と契約先の個別終話を照合するテスト。</returns>
    [Theory]
    [InlineData("ESTABLISHED")]
    [InlineData("RINGING")]
    [InlineData("parent-ended")]
    [InlineData("mute-failed")]
    public async Task NttRecovery(string result)
    {
        using var files = new TestFiles();
        var ct = TestContext.Token;
        var calls = new Calls(files.Repository);
        var options = new PhoneOptions();
        ConfigureNtt(options);
        var phone = new Telephony(options);
        using var handler = new ConferenceHandler { Lost = true, State = result };
        var api = new NttCpaas(options, phone, handler);
        var tools = new CallTools(calls, new(phone, new FakeUpdates(), api));
        var publication = Publication.Initial with { Settings = DepartmentSettings() };
        var id = "NTabc";
        await calls.Start(id, "819000000000", publication, ct);
        await calls.Update(id, c => c with { Status = "answering", Ntt = new("room", "media") }, ct);
        options.NttCpaasTransferEnabled = false;
        var list = new FunctionRequest("lookup", "list", "list_departments", "{}");
        var request = new FunctionRequest("confirmed", "transfer", "request_transfer", """{"departmentId":"sales","purpose":"estimate","confirmed":true}""");
        await tools.Execute(id, publication, list, ct);
        options.NttCpaasTransferEnabled = true;
        await tools.Execute(id, publication, request, ct);
        Assert.Empty((await calls.Get(id, ct))!.Transfers);
        await tools.Execute(id, publication, list, ct);
        await tools.Execute(id, publication, request with { Delegation = "lookup" }, ct);
        await tools.Execute(id, publication, request with { Arguments = request.Arguments.Replace("true", "false") }, ct);
        Assert.Empty((await calls.Get(id, ct))!.Transfers);
        var attempt = Assert.IsType<CallTools.ConferenceTransfer>(await tools.Execute(id, publication, request, ct)).Attempt;
        var job = new NttTransfers.Job(id, attempt.Id);
        options.NttCpaasTransferEnabled = false;
        await Service().Activate(id, attempt.Id, ct);
        await Task.WhenAll(Service().Process(job, ct), Service().Process(job, ct));
        if (result == "mute-failed")
        {
            Assert.Equal(0, handler.Count);
            Assert.Equal("resume", (await calls.Get(id, ct))!.Transfers.Single().Ntt!.Phase);
            return;
        }

        await calls.Update(
            id,
            c => c with
            {
                Ended = result == "parent-ended" ? DateTimeOffset.UtcNow : null,
                Transfers = [c.Transfers.Single() with { Ntt = c.Transfers.Single().Ntt! with { Next = null, Deadline = DateTimeOffset.UtcNow } }],
            },
            ct);
        await Service().Process(job, ct);
        await Service().Process(job, ct);
        Assert.Equal(1, handler.Count);
        var final = (await calls.Get(id, ct))!;
        var transfer = Assert.Single(final.Transfers);
        Assert.Equal("child", transfer.Ntt!.Destination);
        if (result == "ESTABLISHED")
        {
            Assert.Equal("human_connected", final.Status);
            Assert.Equal(new[] { "media" }, handler.HungUp.ToArray());
        }
        else
        {
            Assert.Contains("child", handler.HungUp);
            Assert.DoesNotContain("abc", handler.HungUp);
            Assert.Null(transfer.Ntt.Resumed);
        }

        NttTransfers Service() => new(calls, files.Repository, api, NullLogger<NttTransfers>.Instance);
    }

    /// <summary>部署終了後だけ復旧監視に引き渡し、元の着信への再接続は実行しません。</summary>
    /// <returns>期限直前の競合と通常の復帰を模擬したテスト。</returns>
    /// <param name="lateAnswer">キャンセル直後に部署の応答確認が届いた場合は真。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NttCancellationRequiresTermination(bool lateAnswer)
    {
        using var files = new TestFiles();
        using var handler = new ConferenceHandler();
        var ct = TestContext.Token;
        var options = new PhoneOptions();
        ConfigureNtt(options);
        var api = new NttCpaas(options, new Telephony(options), handler);
        var calls = new Calls(files.Repository);
        var service = new NttTransfers(calls, files.Repository, api, NullLogger<NttTransfers>.Instance);
        var now = DateTimeOffset.UtcNow;
        var job = await service.Schedule("NTabc", Guid.NewGuid().ToString("N"), ct);
        var item = new Transfer(job.Attempt, "d", "t", "sales", "営業", "+81312345678", "見積もり", now.AddSeconds(-21), "dialing")
        {
            Ntt = new("ringing", now, "child"),
        };
        await calls.Start(job.Parent, "819000000000", Publication.Initial, ct);
        await calls.Update(job.Parent, old => old with { Ntt = new("room", "media"), Status = "transferring", Transfers = [item] }, ct);
        await service.Process(job, ct);
        Assert.Equal("canceling", (await calls.Get(job.Parent, ct))!.Transfers.Single().Ntt!.Phase);
        Assert.False(await service.Claim(job.Parent, job.Attempt, ct));
        await service.Notify("media", "CALL_FINISHED", default, ct);
        await service.Notify("child", "CALL_FINISHED", default, ct);
        if (lateAnswer)
        {
            await service.Notify("child", "CALL_ESTABLISHED", default, ct);
        }

        await service.Process(job, ct);
        await service.Process(job, ct);
        await service.Process(job, ct);
        var current = (await calls.Get(job.Parent, ct))!;
        if (lateAnswer)
        {
            Assert.NotNull(current.Ended);
            Assert.Equal("transferred", current.Status);
            Assert.Equal(0, handler.Reconnected);
        }
        else
        {
            Assert.Equal(0, handler.Reconnected);
            Assert.Equal("no-answer", current.Transfers.Single().Result);
            Assert.Equal("recovering", current.Transfers.Single().Ntt!.Phase);
            await service.Notify("media", "CALL_FINISHED", default, ct);
            await service.Process(job, ct);
            Assert.Equal(0, handler.Reconnected);
            Assert.Null((await calls.Get(job.Parent, ct))!.Ended);
        }

        Assert.Empty(handler.Muted);
    }

    /// <summary>有人応答で AI を外し、担当者が意図せず切断した場合だけ復旧を予約します。</summary>
    /// <param name="intentional">終話ボタンで切断する場合は真。</param>
    /// <returns>模擬会議での転送状態の照合。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NttBrowserDisconnect(bool intentional)
    {
        using var files = new TestFiles();
        var ct = TestContext.Token;
        var calls = new Calls(files.Repository);
        var options = new PhoneOptions { NttCpaasWebRtcEnabled = true, NttCpaasTransferEnabled = false };
        ConfigureNtt(options);
        using var handler = new ConferenceHandler { Browser = true };
        handler.Release.TrySetResult();
        var api = new NttCpaas(options, new Telephony(options), handler);
        var service = new NttTransfers(calls, files.Repository, api, NullLogger<NttTransfers>.Instance);
        const string id = "NTabc";
        var item = new Transfer(Guid.NewGuid().ToString("N"), "d", "t", "web", "担当者", string.Empty, "相談", DateTimeOffset.UtcNow, "dialing")
        {
            WebIdentity = "optest",
            Ntt = new("reserved", DateTimeOffset.UtcNow.AddSeconds(20)),
        };
        await calls.Start(id, "819000000000", Publication.Initial, ct);
        await calls.Update(id, c => c with { Status = "transferring", Ntt = new("room", "media"), Transfers = [item] }, ct);
        var job = new NttTransfers.Job(id, item.Id);
        await service.Activate(id, item.Id, ct);
        await service.Process(job, ct);
        await service.Notify("child", "CALL_ESTABLISHED", default, ct);
        await service.Process(job, ct);
        var connected = (await calls.Get(id, ct))!;
        Assert.Equal("web_connected", connected.Status);
        Assert.True(Assert.Single(connected.Segments).OperatorAudio);
        Assert.Equal(new[] { "media" }, handler.HungUp.ToArray());
        await calls.Update(id, c => NttTransfers.Replace(c, c.Transfers.Last() with { HangupRequested = intentional }), ct);
        await service.Notify("child", "CALL_FINISHED", default, ct);
        await service.Process(job, ct);
        await service.Process(job, ct);
        var final = (await calls.Get(id, ct))!;
        Assert.Equal(intentional ? "done" : "recovering", final.Transfers.Last().Ntt!.Phase);
        Assert.Equal(intentional, final.Ended.HasValue);
        Assert.Equal(intentional, handler.HungUp.Contains("abc"));
        Assert.NotNull(final.Segments.Single().Ended);
    }

    private static SettingsInput DepartmentSettings() => Publication.Initial.Settings with
    {
        Departments =
        [
            new("sales", "営業", "見積もり対応", [], "+81312345678", true),
            new("self", "自局", "受付", [], PhoneFactory.Number, true),
            new("disabled", "無効", "無効", [], "+81312345679", false),
            new("web", "有人", "有人", [], string.Empty, true, true),
        ],
    };

    private sealed class ConferenceHandler : HttpMessageHandler, IHttpClientFactory
    {
        private string? attempt;

        public TaskCompletionSource Dialed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<bool> Muted { get; } = new();

        public ConcurrentQueue<string> HungUp { get; } = new();

        public int Count { get; private set; }

        public int Reconnected { get; private set; }

        public string Signature { get; private set; } = string.Empty;

        public bool Browser { get; init; }

        public bool Lost { get; init; }

        public string State { get; init; } = "RINGING";

        public HttpClient CreateClient(string name) => new(this, false);

        public Task<HttpResponseMessage> Handle(HttpRequestMessage request, CancellationToken ct) => SendAsync(request, ct);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("App key", request.Headers.Authorization?.ToString());
            var path = request.RequestUri!.AbsolutePath;
            Assert.StartsWith("/calls/1/", path);
            var raw = path.Split('/')[4];
            if (request.Method == HttpMethod.Get)
            {
                if (path == "/calls/1/conferences/room")
                {
                    return Json(new { participants = new[] { new { callId = "abc" }, new { callId = "media" }, new { callId = "child" } } });
                }

                Assert.Equal("/calls/1/calls/" + raw, path);
                return Json(new { state = raw == "child" ? State : "ESTABLISHED", customData = new { transferId = attempt } });
            }

            if (path.EndsWith("/hangup", StringComparison.Ordinal))
            {
                Assert.Equal("/calls/1/calls/" + raw + "/hangup", path);
                HungUp.Enqueue(raw);
                return Json(new { });
            }

            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (path == "/calls/1/calls/abc/connect")
            {
                Reconnected++;
                Signature = body.GetProperty("callRequest").GetProperty("customData").Text("token");
                return Json(new { conference = new { id = "new-room" }, call = new { id = "new-media" } });
            }

            if (request.Method == HttpMethod.Patch)
            {
                Assert.Equal("/calls/1/conferences/room/call/media", path);
                var muted = body.GetProperty("muted").GetBoolean();
                Assert.Equal(muted, body.GetProperty("deaf").GetBoolean());
                Muted.Enqueue(muted);
                return State == "mute-failed" && muted ? new(HttpStatusCode.BadRequest) : Json(new { });
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/calls/1/conferences/room/call", path);
            Assert.True(Muted.Last());
            Assert.False(body.GetProperty("connectOnEarlyMedia").GetBoolean());
            var call = body.GetProperty("callRequest");
            Assert.Equal("81311112222", call.Text("from"));
            var endpoint = call.GetProperty("endpoint");
            Assert.Equal(Browser ? "WEBRTC" : "PHONE", endpoint.Text("type"));
            Assert.Equal(Browser ? "optest" : "81312345678", endpoint.Text(Browser ? "identity" : "phoneNumber"));
            Assert.Equal(20, call.Integer("connectTimeout"));
            attempt = call.GetProperty("customData").Text("transferId");
            Count++;
            Dialed.TrySetResult();
            if (Lost)
            {
                throw new HttpRequestException();
            }

            await Release.Task.WaitAsync(cancellationToken);
            return Json(new { conference = new { id = "room" }, call = new { id = "child" } });
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
