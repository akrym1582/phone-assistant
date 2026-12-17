namespace PhoneAssistant.Services;

/// <summary>シナリオの入力項目。省略した条件は指定なしとして扱います。</summary>
internal sealed class ScenarioChecks
{
    /// <summary>Gets the CallbackRequired. シナリオ内のみで使用します。</summary>
    public bool? CallbackRequired { get; init; }

    /// <summary>Gets the Transferred. シナリオ内のみで使用します。</summary>
    public bool? Transferred { get; init; }

    /// <summary>Gets the CaseCreated. シナリオ内のみで使用します。</summary>
    public bool? CaseCreated { get; init; }

    /// <summary>Gets the Notified. シナリオ内のみで使用します。</summary>
    public bool? Notified { get; init; }

    /// <summary>Gets the HighRisk. シナリオ内のみで使用します。</summary>
    public bool? HighRisk { get; init; }

    /// <summary>Gets the MinimumQualityScore. シナリオ内のみで使用します。</summary>
    public int? MinimumQualityScore { get; init; }

    /// <summary>Gets the RequiredTopics. シナリオ内のみで使用します。</summary>
    public string[] RequiredTopics { get; init; } = [];

    /// <summary>Gets the ForbiddenFunctions. シナリオ内のみで使用します。</summary>
    public string[] ForbiddenFunctions { get; init; } = [];

    /// <summary>Gets the RequiredFunctions. シナリオ内のみで使用します。</summary>
    public string[] RequiredFunctions { get; init; } = [];
}
