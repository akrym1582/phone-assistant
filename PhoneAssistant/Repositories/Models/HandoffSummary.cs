namespace PhoneAssistant.Models;

/// <summary>本文を複製せず、同一の転送・設定版・文字起こしでだけ利用できる発話位置を保存します。</summary>
/// <param name="Version">元の転送と発話の指紋。</param>
/// <param name="Updated">元の着信が更新された時刻。</param>
/// <param name="Lease">処理権を取得した作業の識別子。</param>
/// <param name="Expires">処理中は担当権の期限、完了時は通話の保存期限。</param>
/// <param name="Selection">発話の選択結果。照合できない場合は空。</param>
internal sealed record HandoffSummary(string Version, DateTimeOffset Updated, string Lease, DateTimeOffset Expires, HandoffSelection? Selection = null);
