using System.Text.Json;

namespace PhoneAssistant.Services;

/// <summary>
/// 委任の成功が確定するまで関数要求を保留します。途中で失敗した応答を受け取っても、部署への発信などの操作を始めません。
/// </summary>
public sealed class Delegations
{
    private readonly Dictionary<string, Dictionary<string, FunctionRequest>> waiting = new(StringComparer.Ordinal);
    private readonly HashSet<string> completed = new(StringComparer.Ordinal);

    /// <summary>
    /// AzureLive のイベントを委任・応答に対応づけ、実行できるものだけを取り出します。失敗、キャンセル、再送は外部操作のきっかけにしません。
    /// </summary>
    /// <param name="envelope">AzureLive が送った委任イベントの外側の JSON オブジェクト。</param>
    /// <returns>いま実行できる関数要求。成功が未確定なら空です。</returns>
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
