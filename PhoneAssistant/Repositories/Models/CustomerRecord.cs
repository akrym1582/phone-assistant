namespace PhoneAssistant.Models;

/// <summary>編集者が確認した顧客情報。</summary>
/// <param name="Id">識別子。</param>
/// <param name="Company">会社名。</param>
/// <param name="Name">氏名。</param>
/// <param name="Department">部署。</param>
/// <param name="Phones">正規化済みの電話番号。</param>
/// <param name="Note">メモ。</param>
/// <param name="Version">更新版。</param>
public sealed record CustomerRecord(
    string Id,
    string Company,
    string Name,
    string Department,
    string[] Phones,
    string Note,
    int Version);
