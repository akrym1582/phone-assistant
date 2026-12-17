namespace PhoneAssistant.Models;

/// <summary>通話をキーに手動介入と転送を直列化し、失効時に音声経路を破棄します。</summary>
/// <param name="Call">着信の履歴 ID。</param>
/// <param name="Attempt">一度だけ承諾できる試行。</param>
/// <param name="Owner">回線に接続中のプロセス。</param>
/// <param name="Media">電話側の接続世代。</param>
/// <param name="Department">受電を再認可する部署。</param>
/// <param name="Label">通知用の部署表示名。</param>
/// <param name="Headline">通知用の匿名化した用件。</param>
/// <param name="Manual">ライブ監視からの介入なら真。</param>
/// <param name="Expires">受電権の失効時刻。</param>
/// <param name="Node">個別に到達できる中継先。</param>
/// <param name="Generation">音声が再接続されるたびに増える世代。</param>
/// <param name="User">排他取得した担当者。</param>
/// <param name="Hash">未使用チケットの SHA-256。</param>
/// <param name="Client">ブラウザー側のプロセス。</param>
/// <param name="Heartbeat">ブラウザー側の最終確認時刻。</param>
/// <param name="Connected">合流が確認された世代。</param>
/// <param name="Closed">処理権を失効済みなら真。</param>
internal sealed record OperatorLease(
    string Call, string Attempt, string Owner, string? Media, string Department, string Label, string Headline, bool Manual,
    DateTimeOffset Expires, int Node, long Generation = 1, string? User = null, string? Hash = null, string? Client = null,
    DateTimeOffset? Heartbeat = null, long Connected = 0, bool Closed = false);
