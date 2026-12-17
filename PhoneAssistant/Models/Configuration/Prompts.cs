namespace PhoneAssistant.Models;

/// <summary>
/// 電話での応答を用途別に組み立てる文面です。冒頭の案内とは別に、情報が足りないときや部署へつなぐときの方針を指定できます。
/// </summary>
/// <param name="System">言語や口調など、通話全体に適用する指示。</param>
/// <param name="Greeting">本人の発話を待つ前に AI が読み上げる案内。録音の告知は着信側でも行います。</param>
/// <param name="Routing">部署候補を絞り、発信者に確認するときの方針。</param>
/// <param name="Fallback">公開ナレッジに答えが見つからないときの応対方針。</param>
public sealed record Prompts(string System, string Greeting, string Routing, string Fallback)
{
    /// <summary>Gets the continuation instructions. 転送後に AI を再接続するときだけ初回案内を置き換えます。</summary>
    public string? Continuation { get; init; }

    /// <summary>Gets the test locale. 実際の通話では空にして設定済みの応対言語を使います。</summary>
    public string? ScenarioLanguage { get; init; }

    /// <summary>Gets a value indicating whether answers are enabled.</summary>
    /// <remarks>応答時の検索と回答の許可。</remarks>
    public bool AllowQa { get; init; }

    /// <summary>Gets a value indicating whether transfers are enabled.</summary>
    /// <remarks>部署照会と転送の許可。</remarks>
    public bool AllowTransfer { get; init; }
}
