namespace PhoneAssistant.Models;

/// <summary>顧客台帳の編集内容。</summary>
/// <param name="Id">識別子。</param>
/// <param name="Company">会社名。</param>
/// <param name="Name">氏名。</param>
/// <param name="Department">部署。</param>
/// <param name="Phones">電話番号。</param>
/// <param name="Note">メモ。</param>
/// <param name="Version">編集開始時の版。</param>
public sealed record CustomerEdit(
    string Id,
    string Company,
    string Name,
    string Department,
    string[] Phones,
    string Note,
    int Version);
