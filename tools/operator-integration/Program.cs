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
if (args.Length != 1 || !options.TwilioWebReady ||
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
builder.Services.AddSingleton<Telephony>();
builder.Services.AddSingleton<NttCpaas>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<IAudioStore, DiskRepository>();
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

var desk = app.Services.GetRequiredService<OperatorDesk>();
var call = "CA" + Guid.NewGuid().ToString("N");
var id = Guid.NewGuid().ToString("N");
desk.Register(call, _ => false);
using var a = await WaitForCalls(phone, first);
using var b = await WaitForCalls(remote, second);
using var unauthorized = await WaitForCalls(remote, outsider, "other");
await VerifyExpired();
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

        // 所属復帰時の重複通知を、次の待機再開の通知として消費しない。
        var restored = await Incoming(b);
        Check(restored.GetProperty("expires").GetDateTimeOffset() == initial[1].GetProperty("expires").GetDateTimeOffset(), "所属復帰で期限が変わった");
        await NoIncoming(b, id);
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

    using var client = new HttpClient { BaseAddress = new Uri(remote.Replace("wss://", "https://", StringComparison.Ordinal)) };
    client.DefaultRequestHeaders.Add("X-Phone-Admin", "1");
    async Task<bool> Register(string user)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/operator/ready/" + id) { Content = JsonContent.Create(new { ticket }) };
        request.Headers.Add("X-Test-User", user);
        using var response = await client.SendAsync(request, ct);
        return response.IsSuccessStatusCode;
    }

    Check(!await Register(outsider) && !await Register(loser), "他人が登録できた");
    Check(await Register(winner) && !await Register(winner), "登録の排他に失敗");
    Check(await offer.Ready.Task.WaitAsync(ct) == OperatorDesk.Address(ticket), "別プロセスで着信先を取得できない");
}
finally
{
    await desk.Finish(offer);
    desk.Register(call, null);
    a.Abort();
    b.Abort();
    await app.StopAsync();
}


Console.WriteLine("複数プロセスで待機、再通知、受話の排他と SDK 登録を確認しました。");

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
