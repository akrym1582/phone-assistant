namespace PhoneAssistant.Models;

/// <summary>受電記録の削除後にも対応できる業務案件。</summary>
/// <param name="Id">識別子。</param>
/// <param name="CallId">通話。</param>
/// <param name="Key">作成理由。</param>
/// <param name="Title">用件。</param>
/// <param name="Priority">優先度。</param>
/// <param name="Status">状態。</param>
/// <param name="Department">部署ID。</param>
/// <param name="Owner">担当者。</param>
/// <param name="Phone">発信者番号。</param>
/// <param name="Created">作成時刻。</param>
/// <param name="Updated">更新時刻。</param>
/// <param name="Due">対応期限。</param>
/// <param name="Version">更新版。</param>
/// <param name="History">対応記録。</param>
public sealed record CaseRecord(
    string Id,
    string CallId,
    string Key,
    string Title,
    string Priority,
    string Status,
    string Department,
    string Owner,
    string? Phone,
    DateTimeOffset Created,
    DateTimeOffset Updated,
    DateTimeOffset? Due,
    int Version,
    CaseHistory[] History);
