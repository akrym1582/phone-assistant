namespace PhoneAssistant.Services;

/// <summary>シナリオの入力項目。省略した条件は指定なしとして扱います。</summary>
internal sealed class ScenarioStep
{
    /// <summary>Gets the Say. シナリオ内のみで使用します。</summary>
    public string? Say { get; init; }
}
