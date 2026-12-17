namespace PhoneAssistant.Services;

/// <summary>台本の入力。公開設定への書き込みを避け、会話内だけで適用します。</summary>
internal sealed class ScenarioScript
{
    /// <summary>Gets the title. レポート上の名前。</summary>
    public string? Name { get; init; }

    /// <summary>Gets the locale. 発信者が使う言語。</summary>
    public string Language { get; init; } = "ja-JP";

    /// <summary>Gets the test identity. 電話の模擬情報。</summary>
    public ScenarioCaller Caller { get; init; } = new();

    /// <summary>Gets the policy. 通話内だけの上書き。</summary>
    public ScenarioPolicy Settings { get; init; } = new();

    /// <summary>Gets the caller turns. 順番に実行する発話。</summary>
    public ScenarioStep[] Steps { get; init; } = [];

    /// <summary>Gets the checks. 未指定なら会話完了で成功。</summary>
    public ScenarioChecks? Expect { get; init; }
}
