namespace PhoneAssistant.Models;

/// <summary>
/// 発信者の用件を担当部署へ結びつける設定です。AI には業務説明を渡し、実際の電話番号の解決はサーバー側で行います。
/// </summary>
/// <param name="Id">表示名を変えても同じ部署を指すための識別子。</param>
/// <param name="Name">発信者に転送先を確認するときの部署名。</param>
/// <param name="Description">同じ単語を含む別部署と区別できる担当範囲。</param>
/// <param name="Examples">どのような用件を受け付けるかを示す具体例。</param>
/// <param name="Number">転送先の E.164 形式の番号。</param>
/// <param name="Enabled">通話中にこの部署を候補として提示できるかどうか。</param>
/// <param name="WebReception">有効にすると電話番号の代わりにブラウザーの待機者へ通知します。</param>
/// <param name="Operators">待機を許可する担当者のテナント ID とユーザー ID の組。</param>
public sealed record Department(string Id, string Name, string Description, string[] Examples, string Number, bool Enabled, bool WebReception = false, string[]? Operators = null);
