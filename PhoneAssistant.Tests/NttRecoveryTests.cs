using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <content>実際の回線を使わず、所有権と接続順の競合を再現します。</content>
public sealed partial class CallTests
{
    /// <summary>応答前に別プロセスが音声を確保し、通知が欠けても同じ発信を繰り返さないことを検証します。</summary>
    /// <param name="lost">追加要求の応答だけを失う場合に真。</param>
    /// <param name="unanswered">部署の無応答が確定した後に復旧する場合に真。</param>
    /// <returns>二つの担当と共有ストアによる試験。</returns>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task NttLeaseHandoff(bool lost, bool unanswered)
    {
        using var files = new TestFiles();
        var store = files.Repository;
        using var wire = new RecoveryWire { LoseResponse = lost };
        var ct = TestContext.Token;
        var calls = new Calls(store);
        var options = new PhoneOptions { BlobEndpoint = "https://blob.test", CosmosEndpoint = "https://cosmos.test" };
        ConfigureNtt(options);
        var clock = new RecoveryClock();
        var api = new NttCpaas(options, new Telephony(options), wire);
        NttRecovery Worker() => new(calls, store, api, options, clock, NullLogger<NttRecovery>.Instance);
        var first = Worker();
        var second = Worker();
        const string id = "NTcaller";
        await calls.Start(id, "anonymous", Publication.Initial, ct);
        var call = await calls.Update(id, c => c with { Status = "ntt_connecting" }, ct);
        await first.Start(call, ct);
        var hello = wire.Hello;
        var original = await first.Accept(hello, ct);
        Assert.NotNull(original);
        Assert.Null(await second.Accept(hello, ct));
        await calls.Update(id, c => c with { Status = "answering" }, ct);
        clock.Advance(5);
        original = await first.Renew(original, ct);
        Assert.NotNull(original);
        Assert.Null(await second.Renew(original, ct));
        if (unanswered)
        {
            var now = clock.GetUtcNow();
            var item = new Transfer("attempt", "d", "t", "a", "経理", string.Empty, "請求書", now, "no-answer")
            {
                Ntt = new("recovering", now.AddSeconds(20), "child", MediaEnded: true),
            };
            await calls.Update(id, c => c with { Transfers = [item], Status = "transferring" }, ct);
        }

        clock.Advance(16);
        Assert.Null(await first.Renew(original, ct));
        var expired = Assert.Single(await first.Due(ct).ToArrayAsync(ct));
        var workers = Task.WhenAll(first.Process(expired, ct), second.Process(expired, ct));
        await wire.Posted.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var receiving = second.Accept(wire.Hello, deadline.Token);
        while ((await store.Read<MediaLease>("nttlease", id, deadline.Token))?.Owner == null)
        {
            await Task.Delay(5, deadline.Token);
        }

        Assert.False(receiving.IsCompleted);
        Assert.Null(await first.Accept(wire.Hello, deadline.Token));
        wire.Release.TrySetResult();
        await workers;
        if (lost)
        {
            clock.Advance(6);
            await first.Process(Assert.Single(await first.Due(ct).ToArrayAsync(ct)), ct);
        }

        var current = await receiving;
        Assert.NotNull(current);
        Assert.Equal(2, current.Generation);
        if (unanswered)
        {
            var transfers = new NttTransfers(calls, store, api, NullLogger<NttTransfers>.Instance);
            Assert.False(await transfers.Claim(id, "attempt", ct, "1"));
            Assert.True(await transfers.Claim(id, "attempt", ct, "2"));
            Assert.False(await transfers.Claim(id, "attempt", ct, "2"));
        }

        Assert.NotEqual(original.Owner, current.Owner);
        Assert.Equal(1, wire.Added);
        Assert.Equal(new NttLink("room", "next", "2"), (await calls.Get(id, ct))!.Ntt);
        Assert.Null(await first.Accept(hello, ct));
        await first.ChildEnded("old", ct);
        await first.Lost(id, "1", ct);
        Assert.NotNull(await second.Renew(current, ct));
        Assert.Null(await calls.OwnedGeneration(id, original.Attempt, ct));
        Assert.Null((await calls.Get(id, ct))!.Ended);
        Assert.Equal(new[] { "mute", "end-old", "post" }, wire.Actions);
    }

    /// <summary>初回 connect の応答消失後も親通話と会議から同じ B を照合します。</summary>
    /// <returns>接続の再送と二重受付がないことの検証。</returns>
    [Fact]
    public async Task NttOpeningResponseLost()
    {
        using var files = new TestFiles();
        using var wire = new RecoveryWire { Scenario = "opening" };
        var ct = TestContext.Token;
        var calls = new Calls(files.Repository);
        var options = new PhoneOptions { BlobEndpoint = "https://blob.test", CosmosEndpoint = "https://cosmos.test" };
        ConfigureNtt(options);
        var clock = new RecoveryClock();
        var api = new NttCpaas(options, new Telephony(options), wire);
        var worker = new NttRecovery(calls, files.Repository, api, options, clock, NullLogger<NttRecovery>.Instance);
        const string id = "NTcaller";
        await calls.Start(id, "anonymous", Publication.Initial, ct);
        await worker.Start(await calls.Update(id, c => c with { Status = "ntt_connecting" }, ct), ct);
        clock.Advance(6);
        await worker.Process(Assert.Single(await worker.Due(ct).ToArrayAsync(ct)), ct);
        Assert.NotNull(await worker.Accept(wire.Hello, ct));
        Assert.Null(await worker.Accept(wire.Hello, ct));
        Assert.Equal(0, wire.Added);
    }

    /// <summary>期限超過、部署通話、所属不明な参加者と発信者の切断で誤再接続しないことを確認します。</summary>
    /// <param name="path">復旧の抑止条件。</param>
    /// <returns>模擬回線への操作を検査するタスク。</returns>
    [Theory]
    [InlineData("disabled")]
    [InlineData("no-blob")]
    [InlineData("no-cosmos")]
    [InlineData("caller-ended")]
    [InlineData("answered")]
    [InlineData("ringing")]
    [InlineData("unknown")]
    [InlineData("uncertain-post")]
    [InlineData("alone")]
    [InlineData("storage")]
    public async Task NttRecoveryGuards(string path)
    {
        using var files = new TestFiles();
        var store = files.Repository;
        using var wire = new RecoveryWire { Scenario = path };
        var ct = TestContext.Token;
        var calls = new Calls(store);
        var options = new PhoneOptions { BlobEndpoint = "https://blob.test", CosmosEndpoint = "https://cosmos.test" };
        Assert.True(options.NttCpaasRecoveryEnabled);
        if (path == "no-blob")
        {
            options.BlobEndpoint = string.Empty;
        }

        if (path == "no-cosmos")
        {
            options.CosmosEndpoint = string.Empty;
        }

        options.NttCpaasRecoveryEnabled = path is not ("disabled" or "alone");
        Assert.Equal(path is not ("disabled" or "alone" or "no-blob" or "no-cosmos"), options.NttRecoveryReady);
        ConfigureNtt(options);
        var clock = new RecoveryClock();
        var api = new NttCpaas(options, new Telephony(options), wire);
        var worker = new NttRecovery(calls, store, api, options, clock, NullLogger<NttRecovery>.Instance);
        const string id = "NTcaller";
        await calls.Start(id, "anonymous", Publication.Initial, ct);
        var call = await calls.Update(id, c => c with { Status = "ntt_connecting" }, ct);
        await worker.Start(call, ct);
        clock.Advance(16);
        Assert.Null(await worker.Accept(wire.Hello, ct));
        if (path is "answered" or "ringing")
        {
            var connected = path == "answered";
            var now = clock.GetUtcNow();
            var item = new Transfer("attempt", "d", "t", "a", "経理", string.Empty, "請求書", now, connected ? "answered" : "dialing", Answered: connected ? now : null)
            {
                Ntt = new(connected ? "connected" : "ringing", now.AddSeconds(20), "child"),
            };
            await calls.Update(id, c => c with { Transfers = [item], Status = connected ? "human_connected" : "transferring" }, ct);
        }

        var due = Assert.Single(await worker.Due(ct).ToArrayAsync(ct));
        if (path == "storage")
        {
            await store.Delete("nttlease", id, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => worker.Process(due, ct));
        }
        else
        {
            await worker.Process(due, ct);
        }

        if (path == "uncertain-post")
        {
            clock.Advance(6);
            await worker.Process(Assert.Single(await worker.Due(ct).ToArrayAsync(ct)), ct);
            clock.Advance(25);
            await worker.Process(Assert.Single(await worker.Due(ct).ToArrayAsync(ct)), ct);
            Assert.Equal("ntt_alert", (await calls.Get(id, ct))!.Status);
            Assert.Equal(1, wire.Added);
            Assert.DoesNotContain("say", wire.Actions);
            Assert.DoesNotContain("end-caller", wire.Actions);
            return;
        }

        if (path == "alone")
        {
            clock.Advance(31);
            await worker.Process(Assert.Single(await worker.Due(ct).ToArrayAsync(ct)), ct);
            Assert.Contains("say", wire.Actions);
            clock.Advance(7);
            await worker.Process(Assert.Single(await worker.Due(ct).ToArrayAsync(ct)), ct);
            Assert.Contains("end-caller", wire.Actions);
        }
        else
        {
            Assert.DoesNotContain("end-caller", wire.Actions);
            Assert.DoesNotContain("say", wire.Actions);
        }

        Assert.Equal(0, wire.Added);
        Assert.Equal(path is "caller-ended" or "alone", (await calls.Get(id, ct))!.Ended != null);
        if (path is "ringing" or "answered" or "unknown" or "storage")
        {
            Assert.Empty(wire.Actions);
        }
    }

    /// <summary>AI だけが切断されたときは同じ電話を使い、確定済みの用件を引き継ぎます。</summary>
    /// <returns>模擬 WebSocket での応対再開。</returns>
    [Fact]
    public async Task NttLiveOnlyReconnect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = timeout.Token;
        using var app = new PhoneFactory();
        var publication = await app.Services.GetRequiredService<SettingsService>().Publish(Publication.Initial.Settings, "initial", ct);
        var calls = app.Services.GetRequiredService<Calls>();
        await calls.Start("NTabc", "anonymous", publication, ct);
        using var media = await OpenNttTestMedia(app, "NTabc", ct);
        var live = await StartAzureLive(app, ct);
        await live.Send(new { type = "session.input_transcript.delta", delta = "invoice", start_ms = 2, end_ms = 50 }, ct);
        await live.Send(new { type = "session.input_transcript.done" }, ct);
        while ((await calls.Get("NTabc", ct))!.Transcripts.Length == 0)
        {
            await Task.Delay(50, ct);
        }

        live.Drop();
        var next = await StartAzureLive(app, ct);
        Assert.Contains("invoice", next.Continuation);
        Assert.Equal(live.Version, next.Version);
        Assert.Equal("connect", Assert.Single(app.Ntt.Actions));
        await next.Receive("session.input_audio.append", ct);
        await EndNttMedia(media, next, ct);
        var current = (await calls.Get("NTabc", ct))!;
        Assert.NotNull(Assert.Single(current.Segments).Ended);
        Assert.Null(current.Ended);
    }

    private sealed class RecoveryClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }

    private sealed class RecoveryWire : HttpMessageHandler, IHttpClientFactory
    {
        private bool ended;

        public bool LoseResponse { get; init; }

        public string Scenario { get; init; } = string.Empty;

        public JsonElement Hello { get; private set; }

        public int Added { get; private set; }

        public List<string> Actions { get; } = [];

        public TaskCompletionSource Posted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                switch (path)
                {
                    case "/calls/1/calls/caller":
                        return Json(new { conferenceId = "room", state = Scenario == "caller-ended" ? "FINISHED" : "ESTABLISHED" });
                    case "/calls/1/calls/old":
                        return Json(new { customData = Hello, endpoint = new { type = "WEBSOCKET" }, state = ended || Scenario == "alone" ? "FINISHED" : "ESTABLISHED" });
                    case "/calls/1/calls/next":
                        return Json(new { state = "ESTABLISHED", customData = Hello, endpoint = new { type = "WEBSOCKET" } });
                    case "/calls/1/conferences/room":
                        string[] ids = Scenario == "unknown" ? ["caller", "other"] : Added > 0 && Scenario != "uncertain-post" ? ["caller", "next"] :
                            ended || Scenario == "alone" ? ["caller"] : ["caller", "old"];
                        return Json(new { id = "room", participants = ids.Select(callId => new { callId, state = "JOINED" }) });
                    default:
                        throw new InvalidDataException();
                }
            }

            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            switch (path)
            {
                case "/calls/1/calls/caller/connect":
                    Hello = body.GetProperty("callRequest").GetProperty("customData");
                    if (Scenario == "opening")
                    {
                        throw new HttpRequestException();
                    }

                    return Json(new { conference = new { id = "room" }, call = new { id = "old" } });
                case "/calls/1/conferences/room/call/old":
                    Assert.True(body.GetProperty("muted").GetBoolean());
                    Assert.True(body.GetProperty("deaf").GetBoolean());
                    Actions.Add("mute");
                    break;
                case "/calls/1/calls/old/hangup":
                    Actions.Add("end-old");
                    ended = true;
                    break;
                case "/calls/1/calls/caller/hangup":
                    Actions.Add("end-caller");
                    break;
                case "/calls/1/calls/caller/say":
                    Actions.Add("say");
                    break;
                case "/calls/1/conferences/room/call":
                    Assert.Equal("WEBSOCKET", body.GetProperty("callRequest").GetProperty("endpoint").Text("type"));
                    Hello = body.GetProperty("callRequest").GetProperty("customData");
                    Added++;
                    Actions.Add("post");
                    Posted.TrySetResult();
                    if (Scenario == "uncertain-post")
                    {
                        throw new HttpRequestException();
                    }

                    await Release.Task.WaitAsync(cancellationToken);
                    if (LoseResponse)
                    {
                        throw new HttpRequestException();
                    }

                    return Json(new { conference = new { id = "room" }, call = new { id = "next" } });
                default:
                    throw new InvalidDataException();
            }

            return Json(new { });
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
