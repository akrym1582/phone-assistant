using PhoneAssistant.Models;

namespace PhoneAssistant.Repositories;

/// <summary>
/// 運用設定と通話履歴を保存する共通の窓口です。種別と識別子で文書を区別するため、同じ識別子を用途ごとに使えます。
/// </summary>
public interface IRecords
{
    /// <summary>
    /// 種別の中から一件の文書を探します。存在しなければ初回着信などとして扱えるよう、例外ではなく空を返します。
    /// </summary>
    /// <typeparam name="T">保存した文書のデータ型。</typeparam>
    /// <param name="kind">設定、通話、保存期限など文書の種別。</param>
    /// <param name="id">同じ種別の中で一意な識別子。</param>
    /// <param name="ct">読み取りを中止するためのトークン。</param>
    /// <returns>見つかった文書。存在しない場合は空です。</returns>
    Task<T?> Read<T>(string kind, string id, CancellationToken ct);

    /// <summary>
    /// 最新の文書を基に作成または変更します。同時書き込みを検出すると変更の計算を再実行することがあるため、変更関数から外部の処理を呼び出さないでください。
    /// </summary>
    /// <typeparam name="T">更新する文書のデータ型。</typeparam>
    /// <param name="kind">文書の種別。</param>
    /// <param name="id">更新する文書の識別子。</param>
    /// <param name="change">現在の文書から保存値を作る関数。初回は空を受け取り、同じインスタンスを返すと更新を省けます。</param>
    /// <param name="ct">保存を中止するためのトークン。</param>
    /// <returns>最終的に保存した文書、または変更がなかったときの既存文書。</returns>
    Task<T> Update<T>(string kind, string id, Func<T?, T> change, CancellationToken ct)
        where T : class;

    /// <summary>
    /// 同一種別の文書を読み進めます。履歴一覧や期限切れの確認など、文書を一件ずつ処理できる用途に使います。
    /// </summary>
    /// <typeparam name="T">文書のデータ型。</typeparam>
    /// <param name="kind">一覧に含める文書の種別。</param>
    /// <param name="ct">列挙を中止するためのトークン。</param>
    /// <returns>順序を保証しない非同期の文書一覧。</returns>
    IAsyncEnumerable<T> List<T>(string kind, CancellationToken ct);

    /// <summary>更新時刻を境界に処理対象を絞ります。</summary>
    /// <param name="since">境界を含む開始時刻。</param>
    /// <param name="ct">列挙の中断。</param>
    /// <returns>更新された着信。</returns>
    IAsyncEnumerable<CallRecord> Changed(DateTimeOffset since, CancellationToken ct) =>
        List<CallRecord>("call", ct).Where(c => c.Updated >= since);

    /// <summary>ページ取得中の追加による重複を防ぐため ID の降順で取得します。</summary>
    /// <typeparam name="T">ID 付き文書。</typeparam>
    /// <param name="kind">対象の種別。</param>
    /// <param name="before">前ページ末尾の ID。空なら先頭から。</param>
    /// <param name="size">最大件数。</param>
    /// <param name="ct">列挙の中断。</param>
    /// <returns>該当ページ。</returns>
    async Task<T[]> Page<T>(string kind, string before, int size, CancellationToken ct)
    {
        var rows = new List<(string Id, T Item)>();
        await foreach (var item in List<T>(kind, ct))
        {
            var id = System.Text.Json.JsonSerializer.SerializeToElement(item, DataJson.Options).GetProperty("id").GetString()!;
            if (string.IsNullOrEmpty(before) || string.CompareOrdinal(id, before) < 0)
            {
                rows.Add((id, item));
            }
        }

        return rows.OrderByDescending(x => x.Id, StringComparer.Ordinal).Take(size).Select(x => x.Item).ToArray();
    }

    /// <summary>新しい操作が追加されても前のページと重複しないよう ID 順に取得します。</summary>
    /// <param name="before">この ID より古い記録を返すための境界。</param>
    /// <param name="ct">読み込みの中止要求。</param>
    /// <returns>新しい順に最大50件の監査記録。</returns>
    Task<AuditEntry[]> AuditPage(string before, CancellationToken ct);

    /// <summary>
    /// 期限切れなどで不要になった文書を削除します。同じ削除を再試行しても、すでに消えていれば完了として扱います。
    /// </summary>
    /// <param name="kind">削除対象の文書種別。</param>
    /// <param name="id">削除する文書の識別子。</param>
    /// <param name="ct">削除を中止するためのトークン。</param>
    /// <returns>削除の完了を待つタスク。</returns>
    Task Delete(string kind, string id, CancellationToken ct);
}
