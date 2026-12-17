namespace PhoneAssistant.Models;

/// <summary>会話本文を再保存せずに音声の所有者と次の照会時刻を条件付きで更新する制御文書です。</summary>
/// <param name="Id">着信履歴のキー。</param>
/// <param name="Generation">接続の世代。新しい発信要求の前だけ増やします。</param>
/// <param name="Attempt">同じ世代への二重接続を防ぐ試行 ID。</param>
/// <param name="Phase">現在の処理。発信結果が不明な間は再送しません。</param>
/// <param name="Due">所有期限または次回照会時刻を表す Unix ミリ秒。</param>
/// <param name="Deadline">今回の復旧を打ち切る時刻。</param>
/// <param name="Expires">履歴と同じ保存期限。</param>
/// <param name="Owner">音声を受け付けたプロセスの起動 ID。</param>
/// <param name="Worker">照合処理の排他用 ID。</param>
/// <param name="Retries">同じ障害に対して実施した追加要求の回数。</param>
/// <param name="Lost">復旧時間を測るための切断検出時刻。</param>
/// <param name="TicketUntil">今回の音声接続を受け付ける期限。</param>
internal sealed record MediaLease(string Id, int Generation, string Attempt, string Phase, long Due,
    DateTimeOffset Deadline, DateTimeOffset Expires, string? Owner = null, string? Worker = null,
    int Retries = 0, DateTimeOffset? Lost = null, long TicketUntil = 0);
