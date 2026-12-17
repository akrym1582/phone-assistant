namespace PhoneAssistant.Models;

/// <summary>更新時点の担当と対応内容。</summary>
/// <param name="At">更新時刻。</param>
/// <param name="Actor">操作者。</param>
/// <param name="Status">状態。</param>
/// <param name="Department">部署。</param>
/// <param name="Owner">担当者。</param>
/// <param name="Priority">優先度。</param>
/// <param name="Due">期限。</param>
/// <param name="Note">対応メモ。</param>
public sealed record CaseHistory(
    DateTimeOffset At,
    string Actor,
    string Status,
    string Department,
    string Owner,
    string Priority,
    DateTimeOffset? Due,
    string Note);
