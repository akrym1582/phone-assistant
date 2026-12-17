using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>言語を追加しても既定応答を失わず、外部接続できないときも音声を取得できます。</summary>
public sealed class LanguagePolicyTests
{
    private static readonly CenterSettings Settings = new(1, ["languages"], ["en-US", "zh-CN", "ko-KR"], string.Empty, string.Empty, 30, 24, string.Empty);

    /// <summary>許可した言語の案内が電話のフレーム単位でアプリに同梱されます。</summary>
    /// <param name="text">発信者が最後に話した内容。</param>
    /// <param name="expected">復旧できなかったときに使う言語。</param>
    [Theory]
    [InlineData(null, "ja-JP")]
    [InlineData("090", "ja-JP")]
    [InlineData("会社に電話します", "ja-JP")]
    [InlineData("Please call back", "en-US")]
    [InlineData("请给我回电话", "zh-CN")]
    [InlineData("안녕하세요", "ko-KR")]
    public void LanguageAndFallbackAudio(string? text, string expected)
    {
        Assert.Equal(expected, LanguagePolicy.Detect(text, Settings));
        Assert.Equal("ja-JP", LanguagePolicy.Detect(text, Settings with { Features = [] }));
        var data = FallbackAudio.Get(expected);
        Assert.InRange(data.Length, 16000, 120000);
        Assert.Equal(0, data.Length % 160);
        Assert.True(data.Distinct().Count() > 20);
        Assert.Equal(expected == "ja-JP", data.SequenceEqual(FallbackAudio.Get("other")));
    }

    /// <summary>言語の重複、未定義の値、無効化した言語がモデルや音声認識へ渡らないことを確認します。</summary>
    [Fact]
    public void OnlyEnabledLanguagesReachPrompts()
    {
        var locales = LanguagePolicy.Locales(Settings with { Languages = ["ko-KR", "ko-KR", "unsupported"] });
        Assert.Equal(["ja-JP", "ko-KR"], locales);
        var instructions = LanguagePolicy.Instructions(locales, null);
        Assert.Contains("韓国語", instructions);
        Assert.DoesNotContain("英語", instructions);
        Assert.DoesNotContain("unsupported", instructions);
        Assert.Contains("英語", LanguagePolicy.Instructions(locales, "en-US"));
        Assert.Equal(["ja-JP"], LanguagePolicy.Locales(Settings with { Features = [] }));
    }
}
