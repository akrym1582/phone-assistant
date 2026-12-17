namespace PhoneAssistant.Models;

/// <summary>発信者の依頼または応対者の約束を原文付きで保持します。</summary>
/// <param name="Kind">callback または promise。</param>
/// <param name="Title">担当者と内容。</param>
/// <param name="Quote">判断に使用した原文。</param>
/// <param name="Due">明示された期限。</param>
public sealed record Commitment(string Kind, string Title, string Quote, DateTimeOffset? Due);
