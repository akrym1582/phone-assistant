namespace PhoneAssistant.Models;

/// <summary>同一通話を一件として集計します。</summary>
/// <param name="Total">母数。</param>
/// <param name="Unresolved">解決できなかった通話数。</param>
/// <param name="UnnecessaryTransfers">不要な転送の疑い。</param>
/// <param name="Misinformation">誤案内の疑い。</param>
/// <param name="HumanRequired">正規の有人手続き。</param>
public sealed record ProposalMeasure(int Total, int Unresolved, int UnnecessaryTransfers, int Misinformation, int HumanRequired);
