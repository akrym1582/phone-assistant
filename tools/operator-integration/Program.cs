using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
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
var inboxes = new Dictionary<WebSocket, HubInbox>();
var invocationId = 0;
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
var probeMode = Environment.GetEnvironmentVariable("OPERATOR_AUDIO_PROBE");
using var unauthorized = probeMode is null ? await WaitForCalls(remote, outsider, "other") : null;
if (unauthorized is not null)
{
    await VerifyExpired();
}

var offer = await desk.Invite(id, "sales", "営業", "見積もり", DateTimeOffset.UtcNow.AddSeconds(20), ct, call: call)
    ?? throw new InvalidOperationException("着信を通知できませんでした。");
try
{
    // 電話側プロセスと別プロセスで同時に受話を要求する。
    var initial = await Task.WhenAll(Incoming(a), Incoming(b));
    if (unauthorized is not null)
    {
        // 同一 WebSocket の待機解除・再開。A の着信はそのまま残す。
        await SetWaiting(b, false, null);
        Check(await Accept(b) == null, "待機解除中に受話できた");
        await SetWaiting(b, true, "sales");
        var replay = await Incoming(b);
        Check(replay.GetProperty("expires").GetDateTimeOffset() == initial[1].GetProperty("expires").GetDateTimeOffset(), "再通知で期限が変わった");
        Check(replay.GetProperty("purpose").GetString() == initial[1].GetProperty("purpose").GetString(), "再通知で用件が変わった");
        await Task.WhenAll(
            NoIncoming(a, id),
            NoIncoming(b, id),
            NoIncoming(unauthorized, id));
        Check(await Accept(unauthorized) == null, "他部署が受話できた");

        inboxes[b].ForgetDismiss(id);
        // 公開版から B の所属を外し、別部署の待機者としても営業の着信を再通知しない。
        var prior = await settings.Current(ct);
        var revised = await settings.Publish(prior.Settings with
        {
            Departments = [.. prior.Settings.Departments.Select(d => d.Id == "sales"
                ? d with { Operators = [$"{tenant}/{first}"] }
                : d with { Operators = [$"{tenant}/{outsider}", $"{tenant}/{second}"] })],
        }, prior.Id, ct);
        try
        {
            await Dismissed(b, id);
            await SetWaiting(b, false, null);
            await SetWaiting(b, true, "other");
            await NoIncoming(b, id);
            Check(await Accept(b) == null, "所属解除後に受話できた");
        }
        finally
        {
            await settings.Publish(prior.Settings, revised.Id, ct);
        }

        // 所属復帰と待機再開は別の通知。確保前の通知を後続の検証に残さない。
        await Incoming(b);
        await SetWaiting(b, false, null);
        await Dismissed(b, id);
        await SetWaiting(b, true, "sales");
        await Incoming(b);
        await NoIncoming(b, id);
    }

    var results = await Task.WhenAll(Accept(a), Accept(b));
    var ticket = results.Single(t => !string.IsNullOrEmpty(t))!;
    var winner = results[0] == ticket ? first : second;
    var loser = winner == first ? second : first;
    if (unauthorized is not null)
    {
        // 音声接続前の確保済み着信も、待機を再開した画面へ再通知しない。
        var loserHub = winner == first ? b : a;
        await Dismissed(loserHub, id);
        await SetWaiting(loserHub, false, null);
        await SetWaiting(loserHub, true, "sales");
        await NoIncoming(loserHub, id);
        Check(await Accept(loserHub) == null, "確保済み着信を再受話できた");
    }
    await Reject(outsider);
    await Reject(loser);

    // どちらが取得しても音声は B に接続し、A と B の合流を必ず検証する。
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

async Task VerifyExpired()
{
    var expiredCall = "CA" + Guid.NewGuid().ToString("N");
    var expiredId = Guid.NewGuid().ToString("N");
    var expires = DateTimeOffset.UtcNow.AddSeconds(8);
    var pending = await desk.Invite(expiredId, "sales", "営業", "期限切れ試験", expires, ct, call: expiredCall)
        ?? throw new InvalidOperationException("期限切れ試験の招待に失敗");
    try
    {
        await Task.WhenAll(Incoming(a, expiredId), Incoming(b, expiredId));
        await SetWaiting(b, false, null);
        while (DateTimeOffset.UtcNow < expires)
        {
            await Task.Delay(50, ct);
        }

        await Dismissed(a, expiredId);
        await SetWaiting(b, true, "sales");
        await NoIncoming(b, expiredId);
        Check(await Accept(b, expiredId) == null, "期限切れ着信を受話できた");
    }
    finally
    {
        await desk.Finish(pending);
    }
}

async Task<ClientWebSocket> WaitForCalls(string endpoint, string user, string department = "sales")
{
    var hub = await Open(endpoint, user, "/operator/hub");
    inboxes.Add(hub, new HubInbox(hub, ct));
    await Text(hub, """{"protocol":"json","version":1}""" + '\u001e');
    await SetWaiting(hub, true, department);
    return hub;
}

async Task SetWaiting(WebSocket hub, bool enabled, string? department)
{
    var result = await Invoke(hub, "SetWaiting", new[] { enabled });
    Check(department == null
        ? result.GetArrayLength() == 0
        : result.EnumerateArray().Any(d => d.GetString() == department), "待機登録の結果が不一致");
}

async Task<JsonElement> Incoming(WebSocket hub, string? attempt = null)
{
    var expected = attempt ?? id;
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeout.CancelAfter(TimeSpan.FromSeconds(6));
    try
    {
        return (await inboxes[hub].Read(item => IsIncoming(item, expected), timeout.Token)).GetProperty("arguments")[0];
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
    {
        throw new InvalidOperationException("着信通知が届かない: " + expected);
    }
}

async Task Dismissed(WebSocket hub, string attempt)
{
    await inboxes[hub].Read(item => item.TryGetProperty("target", out var target) &&
        target.GetString() == "Dismiss" && item.GetProperty("arguments")[0].GetString() == attempt, ct);
}

async Task NoIncoming(WebSocket hub, string attempt)
{
    using var observation = CancellationTokenSource.CreateLinkedTokenSource(ct);
    observation.CancelAfter(TimeSpan.FromMilliseconds(1500));
    try
    {
        await inboxes[hub].Read(item => IsIncoming(item, attempt), observation.Token);
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested && observation.IsCancellationRequested)
    {
        return;
    }

    throw new InvalidOperationException("不要な着信通知: " + attempt);
}

static bool IsIncoming(JsonElement item, string attempt) =>
    item.TryGetProperty("target", out var target) && target.GetString() == "Incoming" &&
    item.GetProperty("arguments")[0].GetProperty("id").GetString() == attempt;

async Task<string?> Accept(WebSocket hub, string? attempt = null) =>
    (await Invoke(hub, "Accept", new[] { attempt ?? id })).GetString();

async Task<JsonElement> Invoke<T>(WebSocket hub, string target, T[] arguments)
{
    var request = Interlocked.Increment(ref invocationId).ToString(System.Globalization.CultureInfo.InvariantCulture);
    await Text(hub, JsonSerializer.Serialize(new { type = 1, invocationId = request, target, arguments }) + '\u001e');
    var completion = await inboxes[hub].Read(item => item.TryGetProperty("invocationId", out var value) &&
        value.GetString() == request, ct);
    return completion.GetProperty("result");
}

Task Text(WebSocket socket, string value) => socket.SendAsync(Encoding.UTF8.GetBytes(value).AsMemory(), WebSocketMessageType.Text, true, ct).AsTask();

/// <summary>接続ごとに単一の受信ポンプを動かし、完了応答と着信の順序に依存しないようにします。</summary>
internal sealed class HubInbox
{
    private readonly Channel<JsonElement> messages = Channel.CreateUnbounded<JsonElement>();
    private readonly List<JsonElement> deferred = [];

    /// <summary>接続中に届いた通知を保持します。</summary>
    /// <param name="socket">試験用の SignalR 接続。</param>
    /// <param name="ct">試験全体の中止。</param>
    internal HubInbox(WebSocket socket, CancellationToken ct)
    {
        _ = Pump(socket, ct);
    }

    /// <summary>未消費の通知を残したまま目的の通知を取得します。</summary>
    /// <param name="match">目的の通知を判別する条件。</param>
    /// <param name="ct">受信待ちだけを中止する期限。</param>
    /// <returns>条件に一致した通知。</returns>
    internal async Task<JsonElement> Read(Func<JsonElement, bool> match, CancellationToken ct)
    {
        var index = deferred.FindIndex(item => match(item));
        if (index >= 0)
        {
            var found = deferred[index];
            deferred.RemoveAt(index);
            return found;
        }

        while (true)
        {
            var item = await messages.Reader.ReadAsync(ct);
            if (match(item))
            {
                return item;
            }

            deferred.Add(item);
        }
    }

    /// <summary>観測済みの古い取り下げを除き、次の権限変更を独立して検証します。</summary>
    /// <param name="attempt">対象の着信試行。</param>
    internal void ForgetDismiss(string attempt)
    {
        deferred.RemoveAll(item => item.TryGetProperty("target", out var target) &&
            target.GetString() == "Dismiss" && item.GetProperty("arguments")[0].GetString() == attempt);
    }

    private async Task Pump(WebSocket socket, CancellationToken ct)
    {
        var bytes = new byte[8192];
        using var record = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var packet = await socket.ReceiveAsync(bytes.AsMemory(), ct);
                if (packet.MessageType != WebSocketMessageType.Text)
                {
                    throw new InvalidOperationException("SignalR の接続が終了しました。");
                }

                for (var i = 0; i < packet.Count; i++)
                {
                    if (bytes[i] != 0x1e)
                    {
                        record.WriteByte(bytes[i]);
                        continue;
                    }

                    var item = JsonSerializer.Deserialize<JsonElement>(record.ToArray());
                    record.SetLength(0);
                    if (item.TryGetProperty("target", out _) || item.TryGetProperty("invocationId", out _))
                    {
                        messages.Writer.TryWrite(item);
                    }
                }
            }

            messages.Writer.TryComplete();
        }
        catch (Exception error)
        {
            messages.Writer.TryComplete(error);
        }
    }
}
