namespace PhoneAssistant.Models;

/// <summary>
/// 管理画面のライブ一覧で一件だけ差し替えるための通知です。通話終了時は中身のない変更を送り、その行を消します。
/// </summary>
/// <param name="Id">更新または削除する行の通話 ID。</param>
/// <param name="Call">更新後の通話。行を消す場合は空です。</param>
public sealed record LiveChange(string Id, CallRecord? Call);
