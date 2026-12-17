using System.Net;
using System.Net.Http.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <content>Twilio の署名付き通知と音声接続を実際のコントローラーに通す復旧試験です。</content>
public sealed partial class CallTests
{
    /// <summary>突然停止した担当者の後処理がなくても、同一着信で音声を一つだけ再開します。</summary>
    /// <returns>遅延通知、重複接続と録音区間の照合。</returns>
    [Fact]
    public async Task TwilioReplacesLostStreamOnce()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var calls = app.Services.GetRequiredService<Calls>();
        var initial = await IncomingXml(app, http);
        using var first = await OpenMedia(app, MediaToken(initial), ct);
        var ai = await StartAzureLive(app, ct);
        var now = DateTimeOffset.UtcNow;
        await calls.Update(Id, c => c with { Transcripts = [new(c.Segments[0].Id, "caller", now, now, "再発行の件")] }, ct);
        var path = RedirectPath(initial);
        using var unsigned = await http.PostAsync(path, new FormUrlEncodedContent(ParentForm()), ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);
        var replies = await Task.WhenAll(RecoverXml(http, path), RecoverXml(http, path));
        var resumed = Assert.Single(replies, xml => xml.Contains("<Stream", StringComparison.Ordinal));
        Assert.DoesNotContain("<Say", resumed);
        Assert.NotEqual(MediaToken(initial), MediaToken(resumed));
        using var stale = await OpenMedia(app, MediaToken(initial), ct);
        Assert.Null(await stale.Receive(ct));
        using var next = await OpenMedia(app, MediaToken(resumed), ct);
        var restored = await StartAzureLive(app, ct);
        Assert.Contains("再発行の件", restored.Continuation);
        await restored.Receive("session.input_audio.append", ct);
        using var duplicate = await OpenMedia(app, MediaToken(resumed), ct);
        Assert.Null(await duplicate.Receive(ct));
        await EndMedia(first, ai, ct);
        var active = (await calls.Get(Id, ct))!;
        Assert.Null(active.Ended);
        Assert.Equal("answering", active.Status);
        Assert.Equal(2, active.Segments.Length);
        Assert.NotNull(active.Segments[0].Ended);
        Assert.Null(active.Segments[1].Ended);
        Assert.True(active.Partial);
        await EndMedia(next, restored, ct);
        await EndTwilio(app);
        Assert.NotNull((await calls.Get(Id, ct))!.Ended);
        Assert.DoesNotContain("<Stream", await RecoverXml(http, RedirectPath(resumed)));
    }

    /// <summary>二度の再接続後は再入電案内で終了し、古い通知からは再発行しません。</summary>
    /// <returns>上限を超えた応答の検証。</returns>
    [Fact]
    public async Task TwilioLimitsRecovery()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var xml = await IncomingXml(app, http);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            xml = await RecoverXml(http, RedirectPath(xml));
            Assert.Contains("<Stream", xml);
        }

        var path = RedirectPath(xml);
        var exhausted = await RecoverXml(http, path);
        Assert.Contains("<Say", exhausted);
        Assert.Contains("<Hangup", exhausted);
        Assert.DoesNotContain("<Stream", exhausted);
        Assert.DoesNotContain("<Say", await RecoverXml(http, path));
    }

    /// <summary>転送・有人通話を復旧用 TwiML で切り替えないことを確認します。</summary>
    /// <param name="status">復旧の対象外となる状態。</param>
    /// <returns>回線への副作用を検査するタスク。</returns>
    [Theory]
    [InlineData("transferring")]
    [InlineData("web_connected")]
    [InlineData("human_connected")]
    public async Task TwilioProtectsHandoff(string status)
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var path = RedirectPath(await IncomingXml(app, http));
        var calls = app.Services.GetRequiredService<Calls>();
        var ct = TestContext.Token;
        await calls.Update(Id, c => c with { Status = status }, ct);
        Assert.Empty(XDocument.Parse(await RecoverXml(http, path)).Root!.Elements());
        Assert.Equal(status, (await calls.Get(Id, ct))!.Status);
    }

    /// <summary>明示的に無効化した場合は音声終了後の復旧先を渡しません。</summary>
    /// <returns>初回応答の検証。</returns>
    [Fact]
    public async Task TwilioRecoveryCanBeDisabled()
    {
        using var app = new PhoneFactory();
        using var http = app.CreateClient();
        var options = app.Services.GetRequiredService<PhoneOptions>();
        Assert.True(options.TwilioRecoveryEnabled);
        options.TwilioRecoveryEnabled = false;
        var xml = await IncomingXml(app, http);
        Assert.DoesNotContain("<Redirect", xml);
        Assert.Equal(app.Services.GetRequiredService<Telephony>().StreamToken(Id), MediaToken(xml));
    }

    /// <summary>署名付き通知が欠けた場合も、二台のうち一台だけが回線を照会して履歴を確定します。</summary>
    /// <returns>保存済みの担当期限と親通話の状態の検証。</returns>
    [Fact]
    public async Task TwilioLeaseExpiryChecksParent()
    {
        using var files = new TestFiles();
        using var api = new ParentLookup();
        var options = new PhoneOptions
        {
            PublicOrigin = "https://example.test",
            TwilioAccountSid = PhoneFactory.Account,
            TwilioAuthToken = PhoneFactory.Token,
            TwilioNumber = PhoneFactory.Number,
        };
        var clock = new RecoveryClock();
        var store = files.Repository;
        var calls = new Calls(store);
        var phone = new Telephony(options, api);
        var ct = TestContext.Token;
        TwilioRecovery Worker() => new(calls, store, phone, options, clock, NullLogger<TwilioRecovery>.Instance);
        using var first = Worker();
        using var second = Worker();
        await calls.Start(Id, "anonymous", Publication.Initial, ct);
        var initial = await first.Open(Id, "案内", null, ct);
        var call = (await calls.Get(Id, ct))!;
        var token = MediaToken(initial.ToString());
        var owners = await Task.WhenAll(first.Accept(call, token, ct), second.Accept(call, token, ct));
        var lease = Assert.Single(owners, o => o != null)!;
        await calls.Update(Id, old => old with { Status = "answering" }, ct);
        clock.Advance(16);
        await Task.WhenAll(first.Check(lease, ct), second.Check(lease, ct));
        Assert.Equal(1, api.Requests);
        Assert.Equal("twilio_alert", (await calls.Get(Id, ct))!.Status);
        Assert.Null(await first.Accept(call, token, ct));
        var next = await second.Redirect(Id, lease.Attempt, ct);
        var retry = (await calls.Get(Id, ct))!;
        clock.Advance(16);
        Assert.Null(await second.Accept(retry, MediaToken(next.ToString()), ct));
        await second.Check((await store.Read<MediaLease>("twiliolease", Id, ct))!, ct);
        Assert.NotNull((await calls.Get(Id, ct))!.Ended);
        Assert.Equal(2, api.Requests);
    }

    private static Dictionary<string, string> ParentForm() => new()
    {
        ["AccountSid"] = PhoneFactory.Account,
        ["CallSid"] = Id,
        ["To"] = PhoneFactory.Number,
        ["CallStatus"] = "in-progress",
    };

    private static string MediaToken(string xml) =>
        XDocument.Parse(xml).Descendants("Parameter").Single(item => item.Attribute("name")!.Value == "token").Attribute("value")!.Value;

    private static string RedirectPath(string xml) => new Uri(XDocument.Parse(xml).Descendants("Redirect").Single().Value).PathAndQuery;

    private static async Task<string> InitialToken(PhoneFactory app, CancellationToken ct) =>
        MediaToken((await app.Services.GetRequiredService<TwilioRecovery>().Open(Id, "案内", null, ct)).ToString());

    private static async Task<string> IncomingXml(PhoneFactory app, HttpClient http)
    {
        await app.Services.GetRequiredService<SettingsService>().Publish(Publication.Initial.Settings, "initial", TestContext.Token);
        return await RecoverXml(http, "/twilio/incoming");
    }

    private static async Task<string> RecoverXml(HttpClient http, string path)
    {
        using var response = await SignedPost(http, path, ParentForm());
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(TestContext.Token);
    }

    private static async Task EndTwilio(PhoneFactory app)
    {
        using var http = app.CreateClient();
        var form = ParentForm();
        form["CallStatus"] = "completed";
        using var response = await SignedPost(http, "/twilio/status", form);
        response.EnsureSuccessStatusCode();
    }

    private sealed class ParentLookup : HttpMessageHandler, IHttpClientFactory
    {
        public int Requests { get; private set; }

        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.EndsWith($"/Calls/{Id}.json", request.RequestUri!.AbsolutePath);
            Requests++;
            var result = new { sid = Id, account_sid = PhoneFactory.Account, status = Requests == 1 ? "in-progress" : "completed" };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }
}
