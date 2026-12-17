using System.Text.Json;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>発話の有無に応じて、挨拶が重複せずマイクが有効になることを確認します。</summary>
public sealed class ConsoleGreetingTests
{
    /// <summary>無音が続く場合だけ公開済みの挨拶を一度促し、無応答でも待機を終了します。</summary>
    [Fact]
    public void SilentSession()
    {
        var greeting = new ConsoleGreeting("受付です");
        greeting.Observe(new byte[640]);
        Assert.True(greeting.Waiting(TimeSpan.Zero));
        Assert.Null(greeting.Prompt(TimeSpan.FromMilliseconds(1999)));
        var message = JsonSerializer.SerializeToElement(greeting.Prompt(TimeSpan.FromSeconds(2)));
        Assert.Equal("session.instructions.append", message.Text("type"));
        Assert.Equal(JsonValueKind.Null, message.GetProperty("delegation_id").ValueKind);
        Assert.Contains("受付です", message.Text("content"));
        Assert.Null(greeting.Prompt(TimeSpan.FromMilliseconds(2500)));
        Assert.False(greeting.Waiting(TimeSpan.FromSeconds(3)));
        Assert.Null(new ConsoleGreeting(null).Prompt(TimeSpan.FromSeconds(2)));
    }

    /// <summary>第一声が届いたらすぐに話せるようにし、追加の挨拶は要求しません。</summary>
    /// <param name="transcript">音声より先に文字起こしが届く場合は真。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AssistantSpeaksFirst(bool transcript)
    {
        var greeting = new ConsoleGreeting("受付です");
        if (transcript)
        {
            greeting.Observe();
        }
        else
        {
            greeting.Observe([0, 0, 0, 2]);
        }

        Assert.False(greeting.Waiting(TimeSpan.FromMilliseconds(500)));
        Assert.Null(greeting.Prompt(TimeSpan.FromSeconds(2)));
    }
}
