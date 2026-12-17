namespace PhoneAssistant.Models;

/// <summary>複数台で受電を共有するための明示的な切り替えです。</summary>
public sealed partial class PhoneOptions
{
    /// <summary>Gets or sets a value indicating whether shared reception and media relay are enabled together.</summary>
    /// <remarks>既定では同じプロセスだけで待機と受電を行います。</remarks>
    public bool DistributedReceptionEnabled { get; set; }

    /// <summary>Gets or sets a value indicating whether to stop new assignments.</summary>
    /// <remarks>縮退前に新しい受話要求の追加だけを止めます。</remarks>
    public bool OperatorDrain { get; set; }

    /// <summary>Gets or sets the local test operator. 開発用のテスト認証を有効にしたときだけ起動時に設定します。</summary>
    internal string? TestOperatorId { get; set; }
}
