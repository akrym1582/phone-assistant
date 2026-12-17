namespace PhoneAssistant.Models;

/// <summary>
/// 通話の文字起こしを話者と時間で追うための区間です。近接した断片は同じ話者の発言としてまとめられます。
/// </summary>
/// <param name="Segment">断片を出した AI セッションの識別子。</param>
/// <param name="Speaker">発信者または AI を区別する値。</param>
/// <param name="At">発話が始まった時刻。</param>
/// <param name="Until">発話が終わった時刻。</param>
/// <param name="Text">認識または生成された発話。</param>
public sealed record Transcript(string Segment, string Speaker, DateTimeOffset At, DateTimeOffset Until, string Text);
