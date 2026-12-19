using System.Net.Http.Headers;
using System.Text.Json;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using Twilio.Jwt.AccessToken;

namespace PhoneAssistant.Services;

/// <summary>担当者の認証、SDK 登録、終話と録音を扱います。</summary>
internal static class OperatorMedia
{
    /// <summary>受電 API を公開します。</summary>
    /// <param name="app">管理アプリ。</param>
    internal static void Map(WebApplication app)
    {
        app.MapHub<OperatorHub>("/operator/hub");
        var api = app.MapGroup("/operator").RequireAuthorization("View").ExcludeFromDescription();
        api.MapPost("/preflight", Preflight);
        api.MapPost("/token/{id}", TokenFor);
        api.MapPost("/ready/{id}", Ready);
        api.MapPost("/hangup/{call}/{id}", Hangup);
        api.MapPost("/record/{call}/{id}/{index:int}", Upload);
        api.MapGet("/config", (Telephony phone, NttCpaas ntt, OperatorDesk desk, PhoneOptions options) => new
        {
            enabled = desk.Enabled,
            recordingConfigured = options.RecordingConfigured,
            nttRecoveryUnavailable = ntt.Enabled && options.NttCpaasRecoveryEnabled && !options.NttRecoveryReady,
            browser = phone.Configured ? phone.Browser : ntt.Browser,
            external = phone.Configured || (ntt.Enabled && options.NttCpaasTransferEnabled),
        });
    }

    /// <summary>別サイトがサインイン中のブラウザーを使って受話することを防ぎます。</summary>
    /// <param name="request">ブラウザーの Origin と要求先を持つリクエスト。</param>
    /// <returns>要求が同じホストとポートから発行された場合は真。</returns>
    internal static bool ValidOrigin(HttpRequest request) =>
        Uri.TryCreate(request.Headers.Origin, UriKind.Absolute, out var origin) &&
        origin.Authority.Equals(request.Host.Value, StringComparison.OrdinalIgnoreCase);

    private static string? User(HttpContext context) =>
        context.Request.Headers["X-Phone-Admin"] == "1" ? OperatorDesk.Identity(context.User) : null;

    private static async Task<IResult> Preflight(HttpContext context, OperatorDesk desk, PhoneOptions options, NttCpaas ntt, IHttpClientFactory clients, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!desk.Enabled || User(context) is not { } user || (await desk.Departments(user, ct)).Length == 0)
        {
            return Results.Forbid();
        }

        var token = await Issue("check" + Guid.NewGuid().ToString("N"), ntt.Enabled, 60, options, clients, ct);
        return Results.Ok(new { token, provider = ntt.Enabled ? "ntt" : "twilio" });
    }

    private static async Task<IResult> TokenFor(string id, Claim claim, HttpContext context, OperatorDesk desk, Calls calls, PhoneOptions options, NttCpaas ntt, IHttpClientFactory clients, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (User(context) is not { } user || claim.Ticket is not { Length: 64 } ticket ||
            await desk.Authorized(id, ticket, user, ct) is not { } seat || !options.WebEnabled(seat.Call) ||
            await calls.Get(seat.Call, ct) is not { Ended: null } record)
        {
            return Results.Forbid();
        }

        var identity = OperatorDesk.Address(ticket);
        var isNtt = NttCpaas.IsHistoryId(seat.Call);
        if (isNtt != ntt.Enabled || (!isNtt && !options.TwilioWebReady))
        {
            return Results.Conflict();
        }

        var token = await Issue(identity, isNtt, 300, options, clients, ct);
        return Results.Ok(new { token, provider = isNtt ? "ntt" : "twilio", call = seat.Call, record = record.Record && calls.RecordingConfigured, user });
    }

    private static async Task<string> Issue(string identity, bool isNtt, int seconds, PhoneOptions options, IHttpClientFactory clients, CancellationToken ct)
    {
        if (isNtt)
        {
            using var client = clients.CreateClient("NttCpaas");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("App", options.NttCpaasApiKey);
            using var response = await client.PostAsJsonAsync(new Uri(new Uri(options.NttCpaasBaseUrl), "/webrtc/1/token"), new { identity, timeToLive = seconds }, ct);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("token").GetString()!;
        }

        return new Token(options.TwilioAccountSid, options.TwilioApiKeySid, options.TwilioApiKeySecret, identity, expiration: DateTime.UtcNow.AddSeconds(seconds), grants: [new VoiceGrant { IncomingAllow = true }]).ToJwt();
    }

    private static async Task<IResult> Ready(string id, Claim claim, HttpContext context, OperatorDesk desk, CancellationToken ct) =>
        User(context) is { } user && claim.Ticket is { Length: 64 } ticket && await desk.Connect(id, ticket, user, ct)
            ? Results.Ok() : Results.Conflict();

    private static async Task<IResult> Hangup(string call, string id, HttpContext context, Calls calls, CancellationToken ct)
    {
        if (User(context) is not { } user || !CallProviders.IsCallId(call) || await calls.Get(call, ct) == null)
        {
            return Results.Forbid();
        }

        var saved = await calls.Update(
            call,
            old => old.Ended == null &&
                old.Transfers.LastOrDefault() is { Ended: null, WebIdentity: not null } item && item.Id == id && item.OperatorId == user
                ? old with { Transfers = [.. old.Transfers[..^1], item with { HangupRequested = true }] } : old,
            ct);
        return saved.Transfers.LastOrDefault() is { HangupRequested: true } last && last.Id == id && last.OperatorId == user
            ? Results.Ok() : Results.Conflict();
    }

    private static async Task<IResult> Upload(string call, string id, int index, HttpContext context, Calls calls, IAudioStore audio, CancellationToken ct)
    {
        var request = context.Request;
        if (!calls.RecordingConfigured || !CallProviders.IsCallId(call) || !Guid.TryParseExact(id, "N", out _) || User(context) is not { } user ||
            await calls.Get(call, ct) is not { Record: true } record || record.Started.AddDays(record.RetentionDays) <= DateTimeOffset.UtcNow ||
            record.Ended < DateTimeOffset.UtcNow.AddMinutes(-10) ||
            record.Transfers.SingleOrDefault(t => t.Id == id && t.OperatorId == user && t.WebIdentity != null) is not { } item)
        {
            return Results.Forbid();
        }

        // 別タブが進行中の 5 秒分を途中データで確定しないよう、終話後に限り回収する。
        var checkpoint = request.Query["checkpoint"] == "1";
        if (checkpoint && (item.Ended ?? record.Ended) is null)
        {
            return Results.StatusCode(425);
        }

        if (index < 0 || index > 1440 || index > 2 + (((item.Ended ?? record.Ended ?? DateTimeOffset.UtcNow) - item.Started).TotalSeconds / 5) ||
            request.ContentLength is not long size || size is < 0 or > 320000 || size % 4 != 0)
        {
            return Results.BadRequest();
        }

        var format = request.Headers["X-Phone-Recording"].ToString();
        var opus = format == "opus-v1";
        if ((format.Length > 0 && !opus) || (opus && size is 0 or > RecordingOpus.MaxBytes))
        {
            return Results.BadRequest();
        }

        var key = $"web-{id}-{index}";
        var marker = size == 0 ? request.Query["missing"] == "1" ? -2 : -1 : (int)size;
        var bytes = new byte[size];
        await request.Body.ReadExactlyAsync(bytes, ct);
        if (opus)
        {
            var samples = RecordingOpus.Samples(bytes);
            if (samples == 0)
            {
                return Results.BadRequest();
            }

            marker = RecordingOpus.Marker + samples;
        }

        var draft = $"checkpoint-{id}-{index}";
        if (checkpoint && size == 0)
        {
            return Results.BadRequest();
        }

        // 確定版と途中データは別ファイル。別プロセスで遅れて完了する書き込みも確定版を壊さない。
        static int Samples(int value) => value > RecordingOpus.Marker ? value - RecordingOpus.Marker : value / 4;

        bool CanSave(CallRecord current) => !current.DurableBatches.ContainsKey(key) &&
            (!checkpoint || Samples(current.DurableBatches.GetValueOrDefault(draft)) < Samples(marker));

        if (size > 0 && CanSave(record))
        {
            var name = checkpoint ? $"{index}-checkpoint-{marker}" : $"{index}";
            if (opus)
            {
                await RecordingOpus.Save(audio, $"{call}/{id}/{name}", bytes, ct);
            }
            else
            {
                await audio.Put($"{call}/{id}/{name}.pcm", bytes, ct);
            }
        }

        var saved = await calls.Update(
            call,
            old =>
            {
                if (!CanSave(old))
                {
                    return old;
                }

                var batches = new Dictionary<string, int>(old.DurableBatches);
                batches.Remove(draft);
                batches[checkpoint ? draft : key] = marker;
                return old.RefreshAnalysis() with
                {
                    DurableBatches = batches,
                    RecordingReady = false,
                    Segments = [.. old.Segments.Select(s => s.Id == id ? s with { Available = false, PlaybackRevision = null, TranscriptionStatus = null } : s)],
                    Transcripts = [.. old.Transcripts.Where(t => t.Segment != id)],
                };
            },
            ct);
        return saved.DurableBatches.GetValueOrDefault(checkpoint ? draft : key) == marker ? Results.Ok() : Results.Conflict();
    }

    private sealed record Claim(string Ticket);
}
