namespace PhoneAssistant.Models;

/// <summary>検索語や会話本文を含めず、管理操作を追跡するための記録。</summary>
/// <param name="Id">同時に行われた操作を区別する識別子。</param>
/// <param name="At">要求を受け付けた日時。</param>
/// <param name="Actor">利用者の表示名。</param>
/// <param name="ActorId">同名利用者を区別する認証基盤の識別子。</param>
/// <param name="Action">操作の種類。</param>
/// <param name="Target">通話 ID または公開された設定版。</param>
/// <param name="Status">HTTP 応答コード。結果未確定の間は0。</param>
public sealed record AuditEntry(string Id, DateTimeOffset At, string Actor, string? ActorId, string Action, string? Target, int Status)
{
    /// <summary>通話の保存期間から独立した監査記録の保存日数。</summary>
    public const int RetentionDays = 90;

    /// <summary>Gets the changed setting names.</summary>
    /// <remarks>値に含まれる連絡先や個人情報を残さないよう、最上位の項目名だけを保存します。</remarks>
    public string[] Changes { get; init; } = [];
}
