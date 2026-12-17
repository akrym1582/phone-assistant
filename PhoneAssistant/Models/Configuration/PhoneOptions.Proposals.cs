namespace PhoneAssistant.Models;

/// <summary>審査前の改善案は応答に使用しません。</summary>
public sealed partial class PhoneOptions
{
    /// <summary>Gets a value indicating whether to collect evidence. 検索記録と日次集計は明示的に有効化します。</summary>
    public bool KnowledgeProposalsEnabled { get; init; }
}
