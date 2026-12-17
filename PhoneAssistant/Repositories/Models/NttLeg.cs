namespace PhoneAssistant.Models;

/// <summary>API 応答より先に届いた子通話イベントも通話 ID で照合します。</summary>
/// <param name="Expires">未照合の通知を短期で破棄する期限。</param>
/// <param name="Parent">親の履歴キー。</param>
/// <param name="Attempt">部署発信の試行 ID。音声接続なら空。</param>
/// <param name="Answered">応答が確認された時刻。</param>
/// <param name="Result">終話通知の分類。</param>
/// <param name="Reason">回線側の理由コード。</param>
internal sealed record NttLeg(DateTimeOffset Expires, string? Parent = null, string? Attempt = null,
    DateTimeOffset? Answered = null, string? Result = null, string? Reason = null);
