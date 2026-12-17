namespace PhoneAssistant.Services;

/// <summary>シナリオの入力項目。省略した条件は指定なしとして扱います。</summary>
internal sealed class ScenarioCaller
{
    /// <summary>Gets the Phone. シナリオ内のみで使用します。</summary>
    public string? Phone { get; init; }

    /// <summary>Gets the ForwardedFrom. シナリオ内のみで使用します。</summary>
    public string? ForwardedFrom { get; init; }
}
