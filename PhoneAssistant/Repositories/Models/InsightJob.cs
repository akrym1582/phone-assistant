namespace PhoneAssistant.Models;

/// <summary>停止後も再開可能な分析要求。</summary>
/// <param name="Id">通話。</param>
/// <param name="After">応答待ちや再試行の期限。</param>
/// <param name="Attempt">失敗回数。</param>
/// <param name="Force">編集者が再分析を依頼した場合は真。</param>
internal sealed record InsightJob(string Id, DateTimeOffset After, int Attempt, bool Force);
