namespace PhoneAssistant.Models;

/// <summary>通常営業時間に優先する休日・臨時休業の期間です。</summary>
/// <param name="Start">初日を含む現地日付。</param>
/// <param name="End">最終日を含む現地日付。</param>
/// <param name="Message">空なら通常の時間外案内を使用します。</param>
public sealed record Closure(DateOnly Start, DateOnly End, string Message);
