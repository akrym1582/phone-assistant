namespace PhoneAssistant.Models;

/// <summary>引き継ぎの表示と追加推論を別々に有効化します。</summary>
public sealed partial class PhoneOptions
{
    /// <summary>Gets or sets a value indicating whether authorized operators can see transfer details.</summary>
    /// <remarks>有効にすると着信を引き取った担当者と電話転送先部署に転送時点の情報を表示します。</remarks>
    public bool HandoffEnabled { get; set; }

    /// <summary>Gets or sets a value indicating whether to extract key utterances asynchronously.</summary>
    /// <remarks>追加推論による待ちを音声経路から切り離し、障害時も原文を参照可能にします。</remarks>
    public bool HandoffSummaryEnabled { get; set; }
}
