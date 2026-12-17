using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>分散受電時の引き継ぎは現在の接続世代にだけ表示します。</summary>
public sealed partial class OperatorDesk
{
    /// <summary>同じ担当者が再接続中の場合も音声の合流が完了するまで資料を伏せます。</summary>
    /// <param name="call">応答中の着信履歴。</param>
    /// <param name="attempt">受話を確認した最新の試行。</param>
    /// <param name="ct">画面離脱の中止通知。</param>
    /// <returns>単独運用、または分散受電で有効な接続権を確認できた場合は真。</returns>
    internal async Task<bool> AllowsHandoff(CallRecord call, Transfer attempt, CancellationToken ct)
    {
        if (!options.DistributedReceptionEnabled)
        {
            return true;
        }

        var seat = await records.Read<OperatorLease>(LeaseKind, call.Id, ct);
        return seat is { Client: not null, Hash: null } && Active(seat) && seat.Attempt == attempt.Id &&
            seat.User == attempt.OperatorId && seat.Media == call.MediaGeneration &&
            seat.Department == attempt.DepartmentId && seat.Connected == seat.Generation;
    }
}
