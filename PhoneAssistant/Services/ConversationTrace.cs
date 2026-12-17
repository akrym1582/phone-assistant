using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>対話端末のテスト専用に、音声データを除いて発話と関数の実行経過を表示します。</summary>
/// <param name="writer">会話を表示する端末。終了時にも出力先は閉じません。</param>
internal sealed class ConversationTrace(TextWriter writer) : IDisposable
{
    private static readonly JsonSerializerOptions Display = new(DataJson.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private string? speaker;

    /// <inheritdoc/>
    public void Dispose() => EndLine();

    /// <summary>発話の途中でも状態の変化を独立した行に表示します。</summary>
    /// <param name="text">認証情報や音声を含まない状態説明。</param>
    internal void Log(string text)
    {
        EndLine();
        writer.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {Clean(text)}");
    }

    /// <summary>受信イベントから表示する項目だけを選びます。</summary>
    /// <param name="message">テスト中に受け取ったイベント。</param>
    internal void Receive(JsonElement message)
    {
        var type = message.Text("type");
        switch (type)
        {
            case "session.input_transcript.delta":
            case "session.output_transcript.delta":
                var delta = message.Text("delta");
                if (delta.Length == 0)
                {
                    return;
                }

                var name = type == "session.input_transcript.delta" ? "あなた" : "AI";
                if (speaker != name)
                {
                    EndLine();
                    speaker = name;
                    writer.Write($"[{DateTime.Now:HH:mm:ss.fff}] {name} > ");
                }

                writer.Write(Clean(delta));
                if (delta.EndsWith('。') || delta.EndsWith('？') || delta.EndsWith('！') || delta.EndsWith('\n'))
                {
                    EndLine();
                }

                break;
            case "response.event" when message.TryGetProperty("event", out var item):
                var state = item.Text("type");
                if (state is "response.created" or "response.completed" or "response.failed" or "response.incomplete" or "response.cancelled")
                {
                    Log($"委任 {message.Text("delegation_id")} {state}");
                }

                break;
            case "error" when message.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object:
                Log($"エラー {error.Text("code")} {error.Text("message")}");
                break;
            case "session.closed":
                Log(message.TryGetProperty("usage", out var usage) ? $"セッション終了 使用量 {usage}" : "セッション終了");
                break;
        }
    }

    /// <summary>確定した要求だけをテスト用の関数に渡し、引数と実行結果を対応付けます。</summary>
    /// <param name="request">委任の成功後に取得した関数要求。</param>
    /// <param name="knowledge">テスト開始時の公開ナレッジ。</param>
    /// <returns>モデルに返す関数結果の JSON。</returns>
    internal string Execute(FunctionRequest request, Knowledge[] knowledge)
    {
        var label = $"関数 {request.Name} (call_id={request.CallId}, delegation_id={request.Delegation})";
        var start = Stopwatch.GetTimestamp();
        try
        {
            using var args = JsonDocument.Parse(request.Arguments);
            Log($"{label} 開始 引数={JsonSerializer.Serialize(args.RootElement, Display)}");
            object result = request.Name switch
            {
                "search_knowledge" => new { candidates = SettingsService.Search(knowledge, args.RootElement.Text("query")) },
                "record_knowledge_use" => new { recorded = Array.Empty<string>() },
                _ => new { error = "テスト中は転送できません。" },
            };
            var output = JsonSerializer.Serialize(result, DataJson.Options);
            Log($"{label} 終了 {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms 結果={JsonSerializer.Serialize(result, Display)}");
            return output;
        }
        catch (Exception ex)
        {
            Log($"{label} 失敗 {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms {ex.Message}");
            throw;
        }
    }

    private static string Clean(string value) => new(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    private void EndLine()
    {
        if (speaker != null)
        {
            writer.WriteLine();
            speaker = null;
        }
    }
}
