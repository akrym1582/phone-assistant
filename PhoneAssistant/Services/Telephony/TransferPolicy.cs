using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>AI 転送、担当者の介入、障害時の引き取りに共通する予約条件です。</summary>
internal static class TransferPolicy
{
    /// <summary>通話履歴の更新時に再評価し、同じ依頼や旧接続からの重複発信を防ぎます。</summary>
    /// <param name="call">保存直前の履歴。</param>
    /// <param name="attempt">予約する転送試行。</param>
    /// <param name="generation">音声接続の世代。世代管理のない通話では空。</param>
    /// <param name="operatorRequest">担当者への引き取りでは世代がない場合も応対中であることを確認します。</param>
    /// <returns>終了、担当変更、処理中または同じ依頼のいずれにも該当しない場合は真。</returns>
    internal static bool CanReserve(CallRecord call, Transfer attempt, string? generation, bool operatorRequest = false) =>
        call.Ended == null &&
        ((!operatorRequest && generation == null) || (call.MediaGeneration == generation && call.Status == "answering")) &&
        !call.Transfers.Any(t => (t.Delegation == attempt.Delegation && t.ToolCall == attempt.ToolCall) ||
            t.Result is "dialing" or "uncertain" or "answered");
}
