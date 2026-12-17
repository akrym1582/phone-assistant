namespace PhoneAssistant.Models;

/// <summary>改善機能の利用可否と集計の対象版を判別します。</summary>
/// <param name="Enabled">改善機能が有効な場合に真。</param>
/// <param name="PublicationId">レビュー時に再照合する版。</param>
/// <param name="Items">重複を除いた候補。</param>
public sealed record ProposalList(bool Enabled, string PublicationId, KnowledgeProposal[] Items);
