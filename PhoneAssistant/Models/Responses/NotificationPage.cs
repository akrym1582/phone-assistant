namespace PhoneAssistant.Models;

/// <summary>通知一覧。未読数には表示ページ以外も含みます。</summary>
/// <param name="Enabled">画面内通知を表示する場合は真。</param>
/// <param name="Unread">本人が未読の件数。</param>
/// <param name="Items">現在のページ。</param>
/// <param name="More">次ページがある場合は真。</param>
public sealed record NotificationPage(bool Enabled, int Unread, NotificationItem[] Items, bool More);
