using System.Text.Json;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>マイクを開かずに、会話テストの出力とモデルに返す結果を照合します。</summary>
public sealed class ConversationTraceTests
{
    /// <summary>文字起こしの断片をつなぎ、話者の交代と終了時に改行します。</summary>
    [Fact]
    public void Transcript()
    {
        using var output = new StringWriter();
        using (var trace = new ConversationTrace(output))
        {
            trace.Receive(JsonSerializer.SerializeToElement(new { type = "session.input_transcript.delta", delta = "営業" }));
            trace.Receive(JsonSerializer.SerializeToElement(new { type = "session.output_audio.delta", delta = "BASE64" }));
            trace.Receive(JsonSerializer.SerializeToElement(new { type = "session.input_transcript.delta", delta = "時間は" }));
            trace.Receive(JsonSerializer.SerializeToElement(new { type = "session.output_transcript.delta", delta = "朝九時から" }));
        }

        var text = output.ToString();
        Assert.Contains("あなた > 営業時間は" + Environment.NewLine, text);
        Assert.EndsWith("AI > 朝九時から" + Environment.NewLine, text);
        Assert.DoesNotContain("BASE64", text);
    }

    /// <summary>検索条件と結果を日本語で追跡し、失敗した関数も識別できます。</summary>
    [Fact]
    public void Functions()
    {
        using var output = new StringWriter();
        using var trace = new ConversationTrace(output);
        var request = new FunctionRequest("d1", "c1", "search_knowledge", """{"query":"営業時間"}""");
        var result = trace.Execute(request, [new("k1", "受付", "営業時間", "九時から", "営業時間")]);
        using var json = JsonDocument.Parse(result);
        Assert.Equal("k1", json.RootElement.GetProperty("candidates")[0].Text("id"));
        Assert.ThrowsAny<JsonException>(() => trace.Execute(request with { Arguments = "{" }, []));
        var text = output.ToString();
        Assert.Contains("search_knowledge (call_id=c1, delegation_id=d1)", text);
        Assert.Contains("""引数={"query":"営業時間"}""", text);
        Assert.Contains("九時から", text);
        Assert.Contains("ms 結果=", text);
        Assert.Contains("失敗", text);
    }
}
