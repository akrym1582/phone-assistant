using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>転送先と復旧用の音声接続を、先着した通知を失わずに親通話へ関連付けます。</summary>
/// <param name="records">両方の子通話を同じ通話 ID で照合する保存先。</param>
internal sealed class NttLegStore(IRecords records)
{
    /// <summary>通知が未着の場合は空を返します。</summary>
    /// <param name="raw">回線側の子通話 ID。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>照合済みの情報または先着した通知。</returns>
    internal Task<NttLeg?> Read(string raw, CancellationToken ct) => records.Read<NttLeg>("nttleg", raw, ct);

    /// <summary>通知の重複や順序の逆転があっても、確定した項目を維持します。</summary>
    /// <param name="raw">回線側の子通話 ID。</param>
    /// <param name="notice">未照合時の保存期限と通知から判明した項目。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>通知の保存を待つタスク。</returns>
    internal Task Notify(string raw, NttLeg notice, CancellationToken ct) =>
        records.Update<NttLeg>(
            "nttleg",
            raw,
            old => old == null ? notice : old with
            {
                Answered = old.Answered ?? notice.Answered,
                Result = old.Result ?? notice.Result,
                Reason = old.Reason ?? notice.Reason,
            },
            ct);

    /// <summary>一度確定した親と試行は変更せず、別の通話への再利用を拒否します。</summary>
    /// <param name="raw">回線側の子通話 ID。</param>
    /// <param name="parent">元の着信の履歴キー。</param>
    /// <param name="attempt">部署転送の試行 ID。音声接続では空。</param>
    /// <param name="expires">照合後の保存期限。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>先着した応答・終話情報を含む子通話。</returns>
    internal async Task<NttLeg> Bind(string raw, string parent, string? attempt, DateTimeOffset expires, CancellationToken ct)
    {
        var bound = await records.Update<NttLeg>(
            "nttleg",
            raw,
            old => old?.Parent != null ? old : (old ?? new(expires)) with { Parent = parent, Attempt = attempt, Expires = expires },
            ct);
        return bound.Parent == parent && bound.Attempt == attempt ? bound : throw new InvalidDataException();
    }
}
