namespace PhoneAssistant.Services;

/// <summary>シナリオの入力項目。省略した条件は指定なしとして扱います。</summary>
internal sealed class ScenarioPolicy
{
    /// <summary>Gets the AllowQa. シナリオ内のみで使用します。</summary>
    public bool? AllowQa { get; init; }

    /// <summary>Gets the AllowTransfer. シナリオ内のみで使用します。</summary>
    public bool? AllowTransfer { get; init; }

    /// <summary>Gets the Notify. シナリオ内のみで使用します。</summary>
    public bool? Notify { get; init; }
}
