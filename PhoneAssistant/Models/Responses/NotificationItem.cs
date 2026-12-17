namespace PhoneAssistant.Models;

/// <summary>既読状態を利用者ごとに反映した通知。</summary>
/// <param name="Id">既読の対象。</param>
/// <param name="Created">検知日時。</param>
/// <param name="Title">事象。</param>
/// <param name="CallId">受電履歴。</param>
/// <param name="CaseId">関連案件。</param>
/// <param name="State">メールの送信状態。</param>
/// <param name="Read">既読の場合は真。</param>
public sealed record NotificationItem(string Id, DateTimeOffset Created, string Title, string CallId, string? CaseId, string State, bool Read);
