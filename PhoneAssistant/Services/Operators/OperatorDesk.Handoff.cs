using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>応答した担当者の所属を再確認します。</summary>
public sealed partial class OperatorDesk
{
    /// <summary>応答中の担当者に限り資料の閲覧を許可します。</summary>
    /// <param name="call">応答中の着信履歴。</param>
    /// <param name="attempt">受話を確認した最新の試行。</param>
    /// <param name="ct">画面離脱の中止通知。</param>
    /// <returns>応答者の所属が有効なら真。</returns>
    internal async Task<bool> AllowsHandoff(CallRecord call, Transfer attempt, CancellationToken ct)
    {
        return attempt.WebIdentity != null && attempt.Ended == null && call.Ended == null &&
            attempt.OperatorId != null && (await Departments(attempt.OperatorId, ct)).Contains(attempt.DepartmentId);
    }
}
