namespace PhoneAssistant.Repositories;

/// <summary>
/// 録音チャンク、文字起こしの断片、復元した音声を非公開で保管する窓口です。通話 ID と録音区間からファイルの場所を組み立てます。
/// </summary>
public interface IAudioStore
{
    /// <summary>
    /// 指定したキーへ保存します。同じチャンクを再送した場合は同じ場所を更新し、重複した再生ファイルを作りません。
    /// </summary>
    /// <param name="key">通話と区間を区別するストア内のキー。</param>
    /// <param name="data">保存する音声または補助データのバイト列。</param>
    /// <param name="ct">書き込みを中止するためのトークン。</param>
    /// <returns>保存の完了を待つタスク。</returns>
    Task Put(string key, byte[] data, CancellationToken ct);

    /// <summary>
    /// 録音を復元または配信するため、ファイルをバイト列として読み込みます。
    /// </summary>
    /// <param name="key">読み出すファイルのキー。</param>
    /// <param name="ct">読み取りを中止するためのトークン。</param>
    /// <returns>見つかったデータ。保存されていなければ空です。</returns>
    Task<byte[]?> Get(string key, CancellationToken ct);

    /// <summary>
    /// 通話や録音区間に属するファイルのキーを列挙します。実際の音声は必要になったファイルだけを別途読み出せます。
    /// </summary>
    /// <param name="prefix">キーの共通部分。通話や区間の区切りにはスラッシュを含めます。</param>
    /// <param name="ct">列挙を中止するためのトークン。</param>
    /// <returns>条件に合う非同期のキー一覧。</returns>
    IAsyncEnumerable<string> List(string prefix, CancellationToken ct);

    /// <summary>
    /// 保存期間を過ぎたファイルを削除します。すでに存在しないファイルも削除済みとして扱います。
    /// </summary>
    /// <param name="key">削除するファイルのキー。</param>
    /// <param name="ct">削除を中止するためのトークン。</param>
    /// <returns>削除の完了を待つタスク。</returns>
    Task Delete(string key, CancellationToken ct);
}
