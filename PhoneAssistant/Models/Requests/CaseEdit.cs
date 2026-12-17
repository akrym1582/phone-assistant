namespace PhoneAssistant.Models;

/// <summary>担当者が指定できる更新項目。</summary>
/// <param name="Id">識別子。</param>
/// <param name="CallId">通話。</param>
/// <param name="Title">用件。</param>
/// <param name="Priority">優先度。</param>
/// <param name="Status">状態。</param>
/// <param name="Department">部署ID。</param>
/// <param name="Owner">担当者。</param>
/// <param name="Due">期限。</param>
/// <param name="Note">対応メモ。</param>
/// <param name="Version">編集開始時の版。</param>
public sealed record CaseEdit(
    string Id,
    string CallId,
    string Title,
    string Priority,
    string Status,
    string Department,
    string Owner,
    DateTimeOffset? Due,
    string Note,
    int Version);
