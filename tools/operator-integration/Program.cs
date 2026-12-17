using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;

// run.sh が試験専用ディレクトリで起動する二つの Kestrel。アプリ本体に試験用認証を追加しない。
const string tenant = "00000000-0000-0000-0000-000000000001";
const string first = "00000000-0000-0000-0000-000000000002";
const string second = "00000000-0000-0000-0000-000000000003";
const string outsider = "00000000-0000-0000-0000-000000000004";
var builder = WebApplication.CreateBuilder();
var options = builder.Configuration.GetSection("Phone").Get<PhoneOptions>()!;
if (args.Length != 1 || !options.DistributedReceptionEnabled ||
    options.OperatorRelayUrls.Length != 1 || !Local(options.OperatorRelayUrls[0]) ||
    (args[0] != "browser" && !Local(args[0])))
{
    throw new InvalidOperationException("run.sh でループバック上の試験環境を起動してください。");
}

builder.WebHost.UseUrls("https://127.0.0.1:0");
builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IRecords, SharedRecords>();
builder.Services.AddSingleton<IAgentPublisher, OfflinePublisher>();
builder.Services.AddSingleton<Calls>();
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<OperatorRelay>();
builder.Services.AddSingleton<OperatorSignals>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OperatorSignals>());
builder.Services.AddSingleton<OperatorDesk>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OperatorDesk>());
builder.Services.AddSignalR();
builder.Services.AddAuthorization(o => o.AddPolicy("View", p => p.RequireAuthenticatedUser()));
await using var app = builder.Build();
app.UseWebSockets();
app.Use(async (context, next) =>
{
    var user = context.Request.Headers["X-Test-User"].ToString();
    if (user is not (first or second or outsider))
    {
        context.Response.StatusCode = 403;
        return;
    }

    context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tid", tenant), new Claim("oid", user)], "test"));
    await next();
});
app.UseAuthorization();
OperatorMedia.Map(app);
if (args[0] == "browser")
{
    await app.RunAsync();
    return;
}

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
var ct = deadline.Token;
await app.StartAsync(ct);
var phone = app.Urls.Single().Replace("https://", "wss://", StringComparison.Ordinal);
var remote = args[0];
Check(phone != remote, "二つの接続先が同一");
var settings = app.Services.GetRequiredService<SettingsService>();
await settings.Publish(Publication.Initial.Settings with
{
    Departments =
    [
        new("sales", "営業", "見積もり対応", ["見積もり"], string.Empty, true, true, [$"{tenant}/{first}", $"{tenant}/{second}"]),
        new("other", "総務", "総務への連絡", ["採用"], string.Empty, true, true, [$"{tenant}/{outsider}"]),
    ],
}, "initial", ct);

await VerifyGeneration();
var records = app.Services.GetRequiredService<IRecords>();
var desk = app.Services.GetRequiredService<OperatorDesk>();
var call = "CA" + Guid.NewGuid().ToString("N");
var id = Guid.NewGuid().ToString("N");
desk.Register(call, _ => false);
using var a = await WaitForCalls(phone, first);
using var b = await WaitForCalls(remote, second);
var offer = await desk.Invite(id, "sales", "営業", "見積もり", DateTimeOffset.UtcNow.AddSeconds(20), ct, call: call)
    ?? throw new InvalidOperationException("着信を通知できませんでした。");
try
{
    // 電話側プロセスと別プロセスで同時に受話を要求する。
    await Task.WhenAll(Incoming(a), Incoming(b));
    var results = await Task.WhenAll(Accept(a), Accept(b));
    var ticket = results.Single(t => !string.IsNullOrEmpty(t))!;
    var winner = results[0] == ticket ? first : second;
    var loser = winner == first ? second : first;
    await Reject(outsider);
    await Reject(loser);

    // どちらが取得しても音声は B に接続し、A と B の合流を必ず検証する。
    var probeMode = Environment.GetEnvironmentVariable("OPERATOR_AUDIO_PROBE");
    using var browser = await Open(probeMode == "local" ? phone : remote, winner, "/operator/audio/" + id);
    await Text(browser, ticket);
    await offer.Ready.Task.WaitAsync(ct);
    await Reject(winner);
    if (probeMode is "local" or "relay")
    {
        await ProbeAudio(browser, probeMode);
        await Text(browser, "end");
        Check(await offer.End.Task.WaitAsync(ct) == "completed", "計測後の終話が不一致");
        return;
    }

    var caption = """{"type":"caption","text":"試験字幕"}"""u8.ToArray();
    await offer.Captions.Writer.WriteAsync(caption, ct);
    var caller = Enumerable.Repeat((byte)0x34, 160).ToArray();
    var buffer = new byte[4096];
    var audioSeen = false;
    var captionSeen = false;
    using var send = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var pump = SendCaller(send.Token);
    try
    {
        while (!audioSeen || !captionSeen)
        {
            var message = await browser.ReceiveAsync(buffer.AsMemory(), ct);
            Check(message.EndOfMessage, "フレームが分割された");
            if (message.MessageType == WebSocketMessageType.Binary)
            {
                Check(message.Count == 320, "音声フレーム長が不正");
                for (var i = 0; i < 160; i++)
                {
                    Check(AudioCodec.Decode(buffer.AsSpan(i * 2, 2), Codec.Pcm16) == AudioCodec.Decode(caller.AsSpan(i, 1), Codec.Pcmu), "発信者の音声が不一致");
                }

                audioSeen = true;
            }
            else
            {
                Check(message.MessageType == WebSocketMessageType.Text && buffer.AsSpan(0, message.Count).SequenceEqual(caption), "字幕が不一致");
                captionSeen = true;
            }
        }

        var mic = Enumerable.Repeat((byte)0x24, 320).ToArray();
        await browser.SendAsync(mic.AsMemory(), WebSocketMessageType.Binary, true, ct);
        var received = await offer.Microphone.Reader.ReadAsync(ct);
        var expected = new byte[1];
        AudioCodec.Encode(expected, Codec.Pcmu, AudioCodec.Decode(mic.AsSpan(0, 2), Codec.Pcm16));
        Check(received.Length == 160 && received.All(b => b == expected[0]), "担当者の音声が不一致");
        // 旧ソケットを切断し、同じ担当者が新しいチケットだけで再接続できることを確認する。
        while (await records.Read<OperatorLease>("operatorLease", call, ct) is not { Connected: > 0 })
        {
            await Task.Delay(50, ct);
        }

        browser.Abort();
        Check(await Reconnect(loser) == null, "別の担当者が再接続できた");
        string? replacement;
        while ((replacement = await Reconnect(winner)) == null)
        {
            await Task.Delay(100, ct);
        }

        Check(replacement != ticket, "再接続でチケットが更新されなかった");
        await Reject(winner);
        using var resumed = await Open(remote, winner, "/operator/audio/" + id);
        await Text(resumed, replacement);
        var next = await resumed.ReceiveAsync(buffer.AsMemory(), ct);
        Check(next.MessageType == WebSocketMessageType.Binary && next.Count == 320, "再接続で発信者の音声が届かない");
        await resumed.SendAsync(mic.AsMemory(), WebSocketMessageType.Binary, true, ct);
        Check((await offer.Microphone.Reader.ReadAsync(ct)).SequenceEqual(received), "再接続で担当者の音声が不一致");
        await Text(resumed, "end");
        Check(await offer.End.Task.WaitAsync(ct) == "completed", "終話通知が不一致");
    }
    finally
    {
        await send.CancelAsync();
        await pump;
    }

    async Task SendCaller(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                offer.Caller.Writer.TryWrite(caller);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    async Task<string?> Reconnect(string user)
    {
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Add("X-Test-User", user);
        http.DefaultRequestHeaders.Add("X-Phone-Admin", "1");
        var origin = remote.Replace("wss://", "https://", StringComparison.Ordinal);
        using var response = await http.PostAsync(origin + "/operator/reconnect/" + id, null, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("ticket").GetString();
    }

    async Task Reject(string user)
    {
        using var denied = await Open(remote, user, "/operator/audio/" + id);
        await Text(denied, ticket);
        var message = await denied.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), ct);
        Check(message.CloseStatus == WebSocketCloseStatus.PolicyViolation, "担当外または再使用のチケットが受理された");
    }
}
finally
{
    await desk.Finish(offer);
    desk.Register(call, null);
    a.Abort();
    b.Abort();
    await app.StopAsync();
}

Console.WriteLine("分散受電の排他・権限・音声往復・字幕・再接続・終話を確認しました。");

// 送受信の計時を同じ単調時計に揃え、20ms の合成音声の連番を照合する。
async Task ProbeAudio(ClientWebSocket browser, string mode)
{
    const int frames = 100;
    var sent = new long[frames];
    var spoken = new long[frames];
    var toBrowser = new List<double>();
    var toPhone = new List<double>();
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var incoming = ReceiveCaller();
    var outgoing = ReceiveMic();
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
    for (var index = 0; index < frames; index++)
    {
        await timer.WaitForNextTickAsync(ct);
        var code = (byte)(index + 16);
        var wave = Enumerable.Repeat(code, 160).ToArray();
        var mic = new byte[320];
        var sample = AudioCodec.Decode(wave.AsSpan(0, 1), Codec.Pcmu);
        for (var i = 0; i < 160; i++)
        {
            AudioCodec.Encode(mic.AsSpan(i * 2, 2), Codec.Pcm16, sample);
        }

        sent[index] = Stopwatch.GetTimestamp();
        await offer.Caller.Writer.WriteAsync(wave, ct);
        spoken[index] = Stopwatch.GetTimestamp();
        await browser.SendAsync(mic.AsMemory(), WebSocketMessageType.Binary, true, ct);
    }

    stop.CancelAfter(1000);
    await Task.WhenAll(incoming, outgoing);
    Report("caller", toBrowser);
    Report("mic", toPhone);

    async Task ReceiveCaller()
    {
        var buffer = new byte[320];
        var previous = -1;
        while (previous < frames - 1)
        {
            var message = await browser.ReceiveAsync(buffer.AsMemory(), stop.Token);
            var received = Stopwatch.GetTimestamp();
            Check(message.MessageType == WebSocketMessageType.Binary && message.Count == 320, "発信者音声の長さが不正");
            var encoded = new byte[1];
            AudioCodec.Encode(encoded, Codec.Pcmu, AudioCodec.Decode(buffer.AsSpan(0, 2), Codec.Pcm16));
            var index = encoded[0] - 16;
            Check(index > previous && index < frames, "発信者音声の連番が不正");
            toBrowser.Add(Stopwatch.GetElapsedTime(sent[index], received).TotalMilliseconds);
            previous = index;
        }
    }

    async Task ReceiveMic()
    {
        var previous = -1;
        while (previous < frames - 1)
        {
            var bytes = await offer.Microphone.Reader.ReadAsync(stop.Token);
            var received = Stopwatch.GetTimestamp();
            var index = bytes[0] - 16;
            Check(index > previous && index < frames, "担当者音声の連番が不正");
            toPhone.Add(Stopwatch.GetElapsedTime(spoken[index], received).TotalMilliseconds);
            previous = index;
        }
    }

    void Report(string direction, List<double> samples)
    {
        samples.Sort();
        double Percentile(double p) => samples[(int)Math.Ceiling(samples.Count * p) - 1];
        Console.WriteLine(FormattableString.Invariant($"Probe {mode} {direction} lost={frames - samples.Count}/{frames} ms p50={Percentile(.5):F2} p95={Percentile(.95):F2} p99={Percentile(.99):F2} max={Percentile(1):F2}"));
    }
}

// 同じ通話・試行で世代が進んだ後、遅れて届いた旧世代との合流を拒否する。
async Task VerifyGeneration()
{
    var probe = Guid.NewGuid().ToString("N");
    using var current = await RelayConnection.Open(options, 0, probe, probe, 2, RelayProtocol.Phone, ct);
    using var other = await RelayConnection.Open(options, 0, probe, probe, 2, RelayProtocol.Browser, ct);
    var buffer = new byte[256];
    foreach (var wire in new[] { current, other })
    {
        Check(await RelayProtocol.Read(wire, buffer, ct) == 1 && buffer[0] == RelayProtocol.Ready, "中継合流に失敗");
    }

    try
    {
        using var stale = await RelayConnection.Open(options, 0, probe, probe, 1, RelayProtocol.Browser, ct);
        await RelayProtocol.Read(stale, buffer, ct);
        throw new InvalidOperationException("旧世代の接続が受理された");
    }
    catch (WebSocketException)
    {
        // 中継機は受理できない接続を切断する。
    }

    await RelayProtocol.Send(other, new byte[] { RelayProtocol.End }, ct);
    Check(await RelayProtocol.Read(current, buffer, ct) == 1 && buffer[0] == RelayProtocol.End, "旧世代の接続が現行世代を妨げた");
}


static bool Local(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback && uri.Scheme == "wss";

static void Check(bool valid, string message)
{
    if (!valid)
    {
        throw new InvalidOperationException(message);
    }
}

async Task<ClientWebSocket> Open(string endpoint, string user, string path)
{
    var socket = new ClientWebSocket();
    socket.Options.SetRequestHeader("X-Test-User", user);
    socket.Options.SetRequestHeader("Origin", endpoint.Replace("wss://", "https://", StringComparison.Ordinal));
    await socket.ConnectAsync(new Uri(endpoint + path), ct);
    return socket;
}

async Task<ClientWebSocket> WaitForCalls(string endpoint, string user)
{
    var hub = await Open(endpoint, user, "/operator/hub");
    await Text(hub, """{"protocol":"json","version":1}""" + '\u001e');
    await Text(hub, """{"type":1,"invocationId":"ready","target":"SetWaiting","arguments":[true]}""" + '\u001e');
    var result = await ReadHub(hub, "invocationId", "ready");
    Check(result.GetProperty("result")[0].GetString() == "sales", "待機登録に失敗");
    return hub;
}

async Task Incoming(WebSocket hub)
{
    var message = await ReadHub(hub, "target", "Incoming");
    Check(message.GetProperty("arguments")[0].GetProperty("id").GetString() == id, "着信の ID が不一致");
}

async Task<string?> Accept(WebSocket hub)
{
    var invocation = new { type = 1, invocationId = "answer", target = "Accept", arguments = new[] { id } };
    await Text(hub, JsonSerializer.Serialize(invocation) + '\u001e');
    var completion = await ReadHub(hub, "invocationId", "answer");
    return completion.GetProperty("result").GetString();
}

Task Text(WebSocket socket, string value) => socket.SendAsync(Encoding.UTF8.GetBytes(value).AsMemory(), WebSocketMessageType.Text, true, ct).AsTask();

async Task<JsonElement> ReadHub(WebSocket socket, string field, string expected)
{
    var bytes = new byte[8192];
    while (true)
    {
        var message = await socket.ReceiveAsync(bytes.AsMemory(), ct);
        Check(message.MessageType == WebSocketMessageType.Text && message.EndOfMessage, "SignalR の応答が不正");
        foreach (var json in Encoding.UTF8.GetString(bytes, 0, message.Count).Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
        {
            var item = JsonSerializer.Deserialize<JsonElement>(json);
            if (item.TryGetProperty(field, out var value) && value.GetString() == expected)
            {
                return item;
            }
        }
    }
}
