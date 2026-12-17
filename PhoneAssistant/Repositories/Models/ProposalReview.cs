namespace PhoneAssistant.Models;

/// <summary>原通話のリンクや引用を保持しない編集者の判断です。</summary>
/// <param name="Id">改善案。</param>
/// <param name="Version">審査版。</param>
/// <param name="Expires">失効期限。</param>
/// <param name="Decision">下書き本文を除く入力。</param>
internal sealed record ProposalReview(string Id, int Version, DateTimeOffset Expires, ReviewProposal Decision);
