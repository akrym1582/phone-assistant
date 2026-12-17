namespace PhoneAssistant.Models;

/// <summary>AI は出典を検証できる発話番号だけを返します。</summary>
/// <param name="Heard">聞き取った情報に対応する発信者の発言。</param>
/// <param name="Guidance">すでに行った案内。</param>
/// <param name="Corrections">直近の訂正。</param>
/// <param name="Pending">まだ確認の必要な質問。</param>
internal sealed record HandoffSelection(int[]? Heard, int[]? Guidance, int[]? Corrections, int[]? Pending);
