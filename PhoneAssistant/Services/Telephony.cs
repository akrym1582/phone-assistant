using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using Twilio.Clients;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Security;
using Twilio.TwiML;
using Twilio.Types;
using Connect = Twilio.TwiML.Voice.Connect;
using Dial = Twilio.TwiML.Voice.Dial;
using Number = Twilio.TwiML.Voice.Number;
using Say = Twilio.TwiML.Voice.Say;

namespace PhoneAssistant.Services;

public interface ITwilioUpdates
{
    Task Update(string call, VoiceResponse response);
}

public sealed class Telephony(PhoneOptions options, IHttpClientFactory? clients = null) : ITwilioUpdates
{
    public bool Configured => Uri.TryCreate(options.PublicOrigin, UriKind.Absolute, out var origin) &&
        origin.Scheme == "https" && origin.AbsolutePath == "/" && origin.Query.Length == 0 && origin.Fragment.Length == 0
        && !string.IsNullOrWhiteSpace(options.TwilioAuthToken) && !string.IsNullOrWhiteSpace(options.TwilioAccountSid)
        && !string.IsNullOrWhiteSpace(options.TwilioNumber);

    public string Url(string path) => options.PublicOrigin.TrimEnd('/') + path;

    public bool Validate(HttpRequest request, Dictionary<string, string> form)
    {
        if (!Configured || !request.Headers.TryGetValue("X-Twilio-Signature", out var signature))
        {
            return false;
        }

        var publicUrl = Url(request.PathBase + request.Path + request.QueryString);
        var validator = new RequestValidator(options.TwilioAuthToken);
        return validator.Validate(publicUrl, form, signature!)
            || (request.HttpContext.WebSockets.IsWebSocketRequest && validator.Validate(publicUrl + "/", form, signature!));
    }

    public bool Accepts(string account, string number) => account == options.TwilioAccountSid && number == options.TwilioNumber;
    public bool Owns(string account) => account == options.TwilioAccountSid;

    public string StreamToken(string call) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.TwilioAuthToken), Encoding.UTF8.GetBytes(call)));

    public bool CanStream(string call, string presented) => CryptographicOperations.FixedTimeEquals(
        Encoding.ASCII.GetBytes(StreamToken(call)), Encoding.ASCII.GetBytes(presented));

    public VoiceResponse Stream(string id, string? notice)
    {
        var response = new VoiceResponse();
        if (!string.IsNullOrWhiteSpace(notice))
        {
            response.Say(notice, language: Say.LanguageEnum.JaJp);
        }

        var stream = new Twilio.TwiML.Voice.Stream(url: new UriBuilder(Url("/twilio/media")) { Scheme = "wss", Port = -1 }.Uri.AbsoluteUri);
        stream.Parameter("token", StreamToken(id));
        var connect = new Connect();
        connect.Append(stream);
        response.Append(connect);
        return response;
    }

    public VoiceResponse Dial(string call, Transfer transfer)
    {
        var response = new VoiceResponse();
        var dial = new Dial(action: new Uri(Url($"/twilio/dial-result?attempt={Uri.EscapeDataString(transfer.Id)}")),
            method: Twilio.Http.HttpMethod.Post, timeout: 20, answerOnBridge: true);
        dial.Append(new Number(transfer.Number, statusCallbackEvent: [Number.EventEnum.Answered],
            statusCallback: new Uri(Url($"/twilio/dial-status?call={Uri.EscapeDataString(call)}&attempt={Uri.EscapeDataString(transfer.Id)}")),
            statusCallbackMethod: Twilio.Http.HttpMethod.Post));
        response.Append(dial);
        return response;
    }

    public async Task Update(string call, VoiceResponse response)
    {
        using var transport = clients?.CreateClient("Twilio") ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        transport.Timeout = TimeSpan.FromSeconds(8);
        var client = new TwilioRestClient(options.TwilioAccountSid, options.TwilioAuthToken,
            httpClient: new Twilio.Http.SystemNetHttpClient(transport));
        await CallResource.UpdateAsync(call, twiml: new Twiml(response.ToString()), client: client);
    }

    public static bool IsCallId(string? value) => value is not null && Regex.IsMatch(value, @"^CA[a-fA-F0-9]{32}$");
}

public sealed class CallTools(Calls calls, Telephony telephony, ITwilioUpdates updates)
{
    private readonly Dictionary<string, string> candidates = new(StringComparer.Ordinal);
    private readonly HashSet<string> returnedKnowledge = new(StringComparer.Ordinal);

    public async Task<object> Execute(string call, Publication publication, FunctionRequest request, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(request.Arguments);
        var fields = json.RootElement;
        switch (request.Name)
        {
            case "search_knowledge":
                var items = SettingsService.Search(publication.Knowledge, fields.Text("query"));
                returnedKnowledge.UnionWith(items.Select(i => i.Id));
                return new { candidates = items };
            case "record_knowledge_use":
                var ids = fields.GetProperty("ids").EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String)
                    .Select(id => id.GetString()!).Where(returnedKnowledge.Contains).Distinct().ToArray();
                if (ids.Length > 0)
                {
                    await calls.Update(call, current => current with { KnowledgeIds = [.. current.KnowledgeIds.Concat(ids).Distinct()] }, ct);
                }

                return new { recorded = ids };
            case "list_departments":
                var departments = publication.Settings.Departments.Where(d => d.Enabled).ToArray();
                foreach (var candidate in departments)
                {
                    candidates[candidate.Id] = request.Delegation;
                }

                return new { departments = departments.Select(d => new { d.Id, d.Name, d.Description, d.Examples }) };
            case "request_transfer":
                return await Transfer(call, publication, request, fields, ct);
            default:
                return new { error = "未定義の関数です。" };
        }
    }

    private async Task<object> Transfer(string call, Publication publication, FunctionRequest request, JsonElement fields, CancellationToken ct)
    {
        var departmentId = fields.Text("departmentId");
        if (!fields.TryGetProperty("confirmed", out var confirmed) || confirmed.ValueKind != JsonValueKind.True ||
            (!candidates.TryGetValue(departmentId, out var listed) || listed == request.Delegation) || string.IsNullOrWhiteSpace(fields.Text("purpose")))
        {
            return new { error = "部署を照会し、発信者に転送先を確認してください。" };
        }

        var department = publication.Settings.Departments.SingleOrDefault(d => d.Enabled && d.Id == departmentId);
        if (department is null)
        {
            return new { error = "有効な転送先がありません。" };
        }

        var reservation = new Transfer(Guid.NewGuid().ToString("N"), request.Delegation, request.CallId, department.Id,
            department.Name, department.Number, fields.Text("purpose"), DateTimeOffset.UtcNow, "dialing");
        var reserved = await calls.Update(call, old => old.Ended is not null || old.Transfers.Any(t =>
            (t.Delegation == request.Delegation && t.ToolCall == request.CallId) || t.Result is "dialing" or "uncertain" or "answered")
                ? old : old with { Transfers = [.. old.Transfers, reservation], Status = "transferring" }, ct);
        if (!reserved.Transfers.Any(t => t.Id == reservation.Id))
        {
            return new { status = "duplicate_or_unavailable" };
        }

        try
        {
            await updates.Update(call, telephony.Dial(call, reservation));
            return new { status = "dialing", attempt = reservation.Id };
        }
        catch (Twilio.Exceptions.ApiException e) when (e.Status is >= 400 and < 500 && e.Status is not (408 or 429))
        {
            await Complete(call, reservation.Id, "failed", ct);
            return new { error = "転送に失敗しました。" };
        }
        catch (Exception)
        {
            await calls.Update(call, old => old with
            {
                Transfers = [.. old.Transfers.Select(t => t.Id == reservation.Id && t.Result == "dialing" ? t with { Result = "uncertain" } : t)],
            }, ct);
            return new { error = "転送の接続結果を確認しています。" };
        }
    }

    public Task<CallRecord> Answered(string call, string attempt, CancellationToken ct) =>
        calls.Update(call, old =>
        {
            var current = old.Transfers.LastOrDefault();
            if (old.Ended is not null || current is null || current.Id != attempt || current.Ended is not null || current.Answered is not null)
            {
                return old;
            }

            return old with
            {
                Status = "human_connected",
                Transfers = [.. old.Transfers.Select(t => t.Id == attempt
                    ? t with { Result = "answered", Answered = DateTimeOffset.UtcNow } : t)],
            };
        }, ct);

    public Task<CallRecord> Complete(string call, string attempt, string result, CancellationToken ct) =>
        calls.Update(call, old =>
        {
            var index = Array.FindIndex(old.Transfers, t => t.Id == attempt && t.Ended is null);
            if (index < 0)
            {
                return old;
            }

            var transfers = (Transfer[])old.Transfers.Clone();
            transfers[index] = transfers[index] with { Result = result, Ended = DateTimeOffset.UtcNow };
            return old with
            {
                Transfers = transfers,
                Status = result == "completed" ? "transferred" : old.Ended is not null ? old.Status : "starting",
                Ended = old.Ended ?? (result == "completed" ? DateTimeOffset.UtcNow : null),
            };
        }, ct);
}

public sealed record FunctionRequest(string Delegation, string CallId, string Name, string Arguments);

public sealed class Delegations
{
    private readonly Dictionary<string, Dictionary<string, FunctionRequest>> waiting = new(StringComparer.Ordinal);
    private readonly HashSet<string> completed = new(StringComparer.Ordinal);

    public FunctionRequest[] Handle(JsonElement envelope)
    {
        var delegation = envelope.Text("delegation_id");
        if (delegation.Length == 0 || !envelope.TryGetProperty("event", out var item))
        {
            return [];
        }

        var type = item.Text("type");
        var response = item.TryGetProperty("response", out var snapshot) ? snapshot.Text("id") : item.Text("response_id");
        var key = delegation + ":" + response;
        if (type == "response.output_item.done" && item.TryGetProperty("item", out var tool) && tool.Text("type") == "function_call" &&
            tool.Text("status") == "completed" && tool.Text("call_id") is { Length: > 0 } id && !completed.Contains(key))
        {
            if (!waiting.TryGetValue(key, out var requests))
            {
                requests = [];
                waiting[key] = requests;
            }

            requests.TryAdd(id, new(delegation, id, tool.Text("name"), tool.Text("arguments")));
        }

        if (type is not ("response.completed" or "response.failed" or "response.incomplete" or "response.cancelled"))
        {
            return [];
        }

        if (!completed.Add(key))
        {
            return [];
        }

        waiting.Remove(key, out var direct);
        if (response.Length > 0)
        {
            waiting.Remove(delegation + ":", out var fallback);
            direct ??= fallback;
        }

        return type == "response.completed" && direct is not null ? [.. direct.Values] : [];
    }
}
