namespace PhoneAssistant.Models;

/// <summary>意図ごとに1通話1件の観測です。</summary>
/// <param name="Intent">許可された非個人の意図名。</param>
/// <param name="Evidence">公開版と発話の位置。</param>
/// <param name="Reasons">該当区分。解決時は空。</param>
/// <param name="Urgent">単独でも通知する重大な誤案内疑い。</param>
internal sealed record ProposalFact(string Intent, ProposalEvidence Evidence, string[] Reasons, bool Urgent);
