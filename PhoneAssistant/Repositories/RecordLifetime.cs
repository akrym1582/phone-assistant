using PhoneAssistant.Models;

namespace PhoneAssistant.Repositories;

/// <summary>通知の既読化や分析の変更で保存期限が延びないよう、絶対時刻を基準にします。</summary>
internal static class RecordLifetime
{
    /// <summary>期限切れのローカル文書を識別します。</summary>
    /// <param name="item">保存対象。</param>
    /// <returns>自動削除しない場合は空。</returns>
    internal static DateTimeOffset? Expires(object? item) => item switch
    {
        MediaLease lease => lease.Expires,
        HandoffSummary h => h.Expires,
        ProposalSource source => source.Expires,
        ProposalReview review => review.Expires,
        OperatorLease seat => seat.Expires,
        OperatorPresence presence => presence.Expires,
        OperatorSlot slot => slot.Expires,
        NttLeg leg => leg.Expires,
        CaseRecord c when c.Status is "対応済み" or "対応不要" => c.Updated.AddDays(365),
        NotificationRecord n => n.Created.AddDays(90),
        CallInsights analysis => analysis.Expires,
        _ => null,
    };

    /// <summary>Cosmos DB の書き込み時点での残り秒数を計算します。</summary>
    /// <param name="item">保存対象。</param>
    /// <returns>期限を持たない文書は -1。</returns>
    internal static int Ttl(object item) => item switch
    {
        CallRecord call => call.TimeToLive,
        AuditEntry => AuditEntry.RetentionDays * 86400,
        _ => Expires(item) is { } at ? Math.Max(1, (int)(at - DateTimeOffset.UtcNow).TotalSeconds) : -1,
    };
}
