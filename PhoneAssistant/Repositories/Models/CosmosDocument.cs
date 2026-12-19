namespace PhoneAssistant.Models;

/// <summary>用途別のコンテナーで文書種別と保存期限を管理するための共通形式です。</summary>
/// <typeparam name="T">文書の種別に対応する保存データの型。</typeparam>
/// <param name="Id">パーティション内で一意の識別子。</param>
/// <param name="Kind">文書種別を表すパーティションキー。</param>
/// <param name="Ttl">保存期限までの秒数。期限がないときは -1。</param>
/// <param name="Data">読み取り時に復元するデータ。</param>
internal sealed record CosmosDocument<T>(string Id, string Kind, int Ttl, T Data);
