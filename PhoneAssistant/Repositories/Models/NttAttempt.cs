namespace PhoneAssistant.Models;

/// <summary>再起動しても同じ発信要求を再送しないため、外部操作の前後を区別します。</summary>
/// <param name="Phase">次に実行できる処理。</param>
/// <param name="Deadline">発信開始からの応答期限。</param>
/// <param name="Destination">応答または会議照会で確定した部署側の通話 ID。</param>
/// <param name="Reason">終了時の回線側の理由。</param>
/// <param name="Resumed">復帰案内の送信権を取得した時刻。</param>
/// <param name="Next">次の状態照会が可能な時刻。</param>
/// <param name="Failures">連続して状態を確認できなかった回数。</param>
/// <param name="MediaEnded">AI 側の音声中継が終了した場合に真。</param>
public sealed record NttAttempt(string Phase, DateTimeOffset Deadline, string? Destination = null,
    string? Reason = null, DateTimeOffset? Resumed = null, DateTimeOffset? Next = null, int Failures = 0, bool MediaEnded = false);
