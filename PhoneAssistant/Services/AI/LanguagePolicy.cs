using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>AI、固定音声、担当者の録音後の文字起こしで同じ応対言語を使用します。</summary>
internal static class LanguagePolicy
{
    private static readonly Dictionary<string, string> Names = new()
    {
        ["ja-JP"] = "日本語",
        ["en-US"] = "英語",
        ["zh-CN"] = "中国語（普通話、簡体字）",
        ["ko-KR"] = "韓国語",
    };

    /// <summary>Speech には重複のない対応言語だけを渡します。</summary>
    /// <param name="settings">業務設定。</param>
    /// <returns>先頭は常に日本語。</returns>
    internal static string[] Locales(CenterSettings settings) =>
        [.. Names.Keys.Where(id => id == "ja-JP" || (settings.Has("languages") && settings.Languages.Contains(id)))];

    /// <summary>外部の言語判定が使えない障害案内のため、直近の文字種を確認します。</summary>
    /// <param name="text">発信者の発話。未取得の場合は空。</param>
    /// <param name="settings">許可された言語の設定。</param>
    /// <returns>推定できなければ日本語。</returns>
    internal static string Detect(string? text, CenterSettings settings)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Any(c => c is >= 'ぁ' and <= 'ヿ'))
        {
            return "ja-JP";
        }

        var locale = text.Any(c => c is >= '가' and <= '힣') ? "ko-KR" :
            text.Any(c => c is >= '一' and <= '鿿') ? "zh-CN" :
            text.Count(char.IsAsciiLetter) >= 3 ? "en-US" : "ja-JP";
        return Locales(settings).Contains(locale) ? locale : "ja-JP";
    }

    /// <summary>会話の設定が言語切り替えを許す場合のみ、発話に応じて切り替えます。</summary>
    /// <param name="locales">管理者が許可した言語。</param>
    /// <param name="scenario">テスト時だけ固定する言語。</param>
    /// <returns>Live と委任先に渡す言語指示。</returns>
    internal static string Instructions(string[] locales, string? scenario)
    {
        if (scenario is not null && Names.TryGetValue(scenario, out var name))
        {
            return $"会話テストのため最初の挨拶から{name}で応対してください。";
        }

        return locales.Length <= 1 ? "日本語で応対してください。" :
            $"言語についてはこの指示を優先します。最初の挨拶は日本語です。対応言語は{string.Join("、", locales.Select(id => Names[id]))}です。" +
            "その後は発信者が話す対応言語に切り替え、明示された言語希望を優先します。曖昧なら希望言語を確認してください。ナレッジ検索語は日本語にし、回答を相手の言語に訳してください。";
    }
}
