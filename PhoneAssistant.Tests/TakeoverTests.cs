using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <content>手動介入と障害時の回線切り替えを検証します。</content>
public sealed partial class CallTests
{
    /// <summary>担当部署の登録者だけが一人で通話を取得でき、ブラウザー切断後に AI に戻ることを両回線で確認します。</summary>
    /// <param name="ntt">NTT の L16 音声経路を使う場合は真。</param>
    /// <returns>模擬回線とブラウザーを接続するタスク。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualTakeoverExcludesOtherOperators(bool ntt)
    {
        const string user = "00000000-0000-0000-0000-000000000002";
        const string tenant = "00000000-0000-0000-0000-000000000001";
        using var app = new PhoneFactory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var calls = app.Services.GetRequiredService<Calls>();
        var records = app.Services.GetRequiredService<IRecords>();
        var input = Publication.Initial.Settings with
        {
            Departments = [new("sales", "営業", "見積もり対応", ["見積もり"], string.Empty, true, true, [$"{tenant}/{user}"])],
        };
        var publication = await app.Services.GetRequiredService<SettingsService>().Publish(input, "initial", ct);
        var call = ntt ? "NTabc" : Id;
        await calls.Start(call, "+819000000000", publication, ct);
        using var twilio = ntt ? null : await OpenMedia(app, await InitialToken(app, ct), ct);
        using var media = ntt ? await OpenNttTestMedia(app, call, ct) : null;
        var liveConnection = await StartAzureLive(app, ct);
        await liveConnection.Receive("session.input_audio.append", ct);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Phone.Viewer");
        client.DefaultRequestHeaders.Add("X-Phone-Admin", "1");
        var path = $"/api/live/{call}/takeover";
        var center = await CenterSettings.Load(records, ct);
        await records.Update<CenterSettings>("center", "settings", _ => center with { Features = ["takeover"], Department = "sales" }, ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path, null, ct)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Test-User", user);
        Assert.Equal(!ntt, await client.GetFromJsonAsync<bool>(path, ct));
        await records.Update<CenterSettings>("center", "settings", old => old! with { Features = ["takeover", "nttTakeover"] }, ct);
        var response = await client.PostAsync(path, null, ct);
        response.EnsureSuccessStatusCode();
        var access = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(path, null, ct)).StatusCode);
        Assert.Equal("answering", (await calls.Get(call, ct))!.Status);
        var web = app.Server.CreateWebSocketClient();
        web.ConfigureRequest = request =>
        {
            request.Headers["Origin"] = "http://localhost";
            request.Headers["X-Test-Role"] = "Phone.Viewer";
            request.Headers["X-Test-User"] = user;
        };
        using var browser = await web.ConnectAsync(new Uri("ws://localhost/operator/audio/" + access.Text("id")), ct);
        await SendText(browser, access.Text("ticket"), ct);
        var frame = new byte[320];
        Assert.Equal(320, (await browser.ReceiveAsync(frame.AsMemory(), ct)).Count);
        Assert.Equal("web_connected", (await calls.Get(call, ct))!.Status);
        await browser.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, ct);
        if (media != null)
        {
            Assert.Equal(320, (await media.ReceiveAsync(frame.AsMemory(), ct)).Count);
        }

        await browser.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "disconnect", ct);
        Assert.Contains("operator-disconnected", (await liveConnection.Receive("session.instructions.append", ct)).Text("instructions"));
        Assert.Equal("answering", (await calls.Get(call, ct))!.Status);
        if (media != null)
        {
            await EndNttMedia(media, liveConnection, ct);
            return;
        }

        await twilio!.Send(new { @event = "stop" }, ct);
        await liveConnection.Receive("session.close", ct);
        await liveConnection.Send(new { type = "session.closed" }, ct);
        while (await twilio.Receive(ct) != null)
        {
            // 担当者の音声や再生確認を読み切ってから一時ストアを破棄します。
        }
    }

    /// <summary>連続する接続失敗で代替音声が送信され、障害の対応案件が残ることを検証します。</summary>
    /// <param name="allowTransfer">自動転送を許可した場合だけ共通受付への呼び出しを試みます。</param>
    /// <returns>再接続と障害時の案内を待つタスク。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NttFallbackCreatesFaultCaseAndPlaysOfflineAudio(bool allowTransfer)
    {
        using var app = new PhoneFactory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        const string call = "NTabc";
        var records = app.Services.GetRequiredService<IRecords>();
        var center = await CenterSettings.Load(records, ct);
        await records.Update<CenterSettings>("center", "settings", _ => center with { Features = ["fallback", "cases", "nttTakeover"], Department = "sales" }, ct);
        var input = Publication.Initial.Settings with
        {
            People = [new("担当者", "+81300000000", "test@example.com", string.Empty, string.Empty, AllowTransfer: allowTransfer)],
            Departments = [new("sales", "営業", "見積もり対応", ["見積もり"], string.Empty, true, true, ["00000000-0000-0000-0000-000000000001/00000000-0000-0000-0000-000000000002"])],
        };
        var publication = await app.Services.GetRequiredService<SettingsService>().Publish(input, "initial", ct);
        await app.Services.GetRequiredService<Calls>().Start(call, "+819000000000", publication, ct, "+81300000000");
        using var media = await OpenNttTestMedia(app, call, ct);
        for (var i = 0; i < 3; i++)
        {
            var connection = await app.AzureLive.Connections.Reader.ReadAsync(ct);
            connection.Drop();
        }

        var frame = new byte[320];
        Assert.Equal(320, (await media.ReceiveAsync(frame.AsMemory(), ct)).Count);
        var current = await app.Services.GetRequiredService<Calls>().Get(call, ct);
        Assert.Equal(allowTransfer, current!.Transfers.Any(t => t.Delegation == "fallback" && t.Result == "no-answer"));
        var cases = await records.List<CaseRecord>("case", ct).ToArrayAsync(ct);
        Assert.Contains(cases, item => item.CallId == call && item.Key == "fault");
        await EndNttMedia(media, null, ct);
    }

    private static async Task<WebSocket> OpenNttTestMedia(PhoneFactory app, string call, CancellationToken ct)
    {
        var options = app.Services.GetRequiredService<PhoneOptions>();
        ConfigureNtt(options);
        options.TwilioAccountSid = string.Empty;
        var current = await app.Services.GetRequiredService<Calls>().Update(call, old => old with { Status = "ntt_connecting" }, ct);
        await app.Services.GetRequiredService<NttRecovery>().Start(current, ct);
        var data = app.Ntt.Body.GetProperty("callRequest").GetProperty("customData");
        var wire = await app.Server.CreateWebSocketClient().ConnectAsync(new Uri("ws://localhost/ntt/media"), ct);
        var hello = new Dictionary<string, string>
        {
            ["event"] = "websocket:connected",
            ["content-type"] = "audio/l16;rate=8000",
            ["token"] = data.Text("token"),
            ["historyId"] = call,
            ["generation"] = data.Text("generation"),
            ["attemptId"] = data.Text("attemptId"),
        };
        await SendText(wire, JsonSerializer.Serialize(hello), ct);
        return wire;
    }
}
