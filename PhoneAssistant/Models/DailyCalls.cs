namespace PhoneAssistant.Models;

/// <summary>個人情報を含まない、営業日のタイムゾーンでの日別集計です。</summary>
/// <param name="Date">現地の着信日。</param>
/// <param name="Total">着信総数。</param>
/// <param name="Blocked">応答前に拒否した件数。</param>
/// <param name="Closed">休業日と営業時間外の件数。</param>
/// <param name="Handled">AI が応答した終了済み通話数。</param>
/// <param name="Completed">転送せず正常終了した AI 通話数。</param>
/// <param name="Transferred">転送を試みた AI 通話数。</param>
/// <param name="Seconds">終了済み AI 通話の合計秒数。</param>
public sealed record DailyCalls(DateOnly Date, int Total = 0, int Blocked = 0, int Closed = 0, int Handled = 0,
    int Completed = 0, int Transferred = 0, double Seconds = 0)
{
    /// <summary>着信ごとに一度だけ各指標に加算します。</summary>
    /// <param name="call">集計日の履歴。</param>
    /// <returns>加算後の集計。</returns>
    public DailyCalls Add(CallRecord call)
    {
        var result = this with
        {
            Total = Total + 1,
            Blocked = Blocked + (call.Status == "blocked" ? 1 : 0),
            Closed = Closed + (call.Status is "after_hours" or "holiday" ? 1 : 0),
        };
        if (call.Ended is not { } end || call.AiSessions.Length == 0)
        {
            return result;
        }

        return result with
        {
            Handled = Handled + 1,
            Completed = Completed + (call.Status == "completed" && call.Transfers.Length == 0 ? 1 : 0),
            Transferred = Transferred + (call.Transfers.Length > 0 ? 1 : 0),
            Seconds = Seconds + Math.Max(0, (end - call.Started).TotalSeconds),
        };
    }
}
