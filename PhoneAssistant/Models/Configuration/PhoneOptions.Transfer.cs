namespace PhoneAssistant.Models;

/// <content>待ち時間の調査と即時起床を別々に有効化します。</content>
public sealed partial class PhoneOptions
{
    /// <summary>Gets or sets a value indicating whether transfer notifications are enabled. 無効時は定期照合だけを使います。</summary>
    public bool TransferSignalsEnabled { get; set; }

    /// <summary>Gets or sets the shared limit for concurrent NTT transfer jobs. 定期走査と通知処理の合計で1～32件です。</summary>
    public int NttTransferConcurrency { get; set; } = 8;

    /// <summary>Gets or sets a value indicating whether restricted traces include identifiers. メトリクスには識別子を含めません。</summary>
    public bool TransferTraceIds { get; set; }
}
