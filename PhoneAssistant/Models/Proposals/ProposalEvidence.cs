namespace PhoneAssistant.Models;

/// <summary>原文を転載せず、受電履歴へ戻って照合できる手がかりです。</summary>
/// <param name="CallId">元の履歴。</param>
/// <param name="PublicationId">着信時の公開版。</param>
/// <param name="Candidates">検索にヒットした資料。</param>
/// <param name="Used">回答に採用したと報告された資料。</param>
/// <param name="At">発話位置または検索時刻。</param>
/// <param name="Reason">問題の区分。</param>
public sealed record ProposalEvidence(string CallId, string PublicationId, string[] Candidates, string[] Used, DateTimeOffset At, string Reason);
