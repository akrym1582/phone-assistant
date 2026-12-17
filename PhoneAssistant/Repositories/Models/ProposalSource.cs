namespace PhoneAssistant.Models;

/// <summary>1通話の集計結果を原通話と同じ期限まで保持します。</summary>
/// <param name="Id">着信 ID。</param>
/// <param name="Expires">失効期限。</param>
/// <param name="Department">担当部署。</param>
/// <param name="Language">使用言語。</param>
/// <param name="Facts">意図ごとの照合結果。</param>
internal sealed record ProposalSource(string Id, DateTimeOffset Expires, string Department, string Language, ProposalFact[] Facts);
