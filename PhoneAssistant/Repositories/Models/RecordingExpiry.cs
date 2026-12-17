namespace PhoneAssistant.Models;

/// <summary>
/// 通話の保存期限を別管理する記録です。削除処理はこの期限を見て、通話に属する音声と文字起こしを回収します。
/// </summary>
/// <param name="Id">削除する通話の識別子。</param>
/// <param name="At">その通話のデータを残せる期限。</param>
public sealed record RecordingExpiry(string Id, DateTimeOffset At);
