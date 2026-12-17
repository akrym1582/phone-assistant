namespace PhoneAssistant.Models;

/// <summary>
/// 再生ファイルの波形だけでは分からない、音声の欠落や再生確認の状態を表す時間帯です。
/// </summary>
/// <param name="From">状態が始まった時刻。</param>
/// <param name="To">状態が終わった時刻。</param>
/// <param name="Kind">保存済み、欠落、再生確認済みなど、その区間の状態。</param>
/// <param name="Track">発信者と AI のどちらの音声に対する記録かを示す値。</param>
public sealed record TimeRange(DateTimeOffset From, DateTimeOffset To, string Kind, string Track = "");
