namespace PhoneAssistant.Models;

/// <summary>転送元を特定できない場合も、氏名や番号を仮登録せず応対範囲と報告先を指定します。</summary>
/// <param name="AllowQa">公開ナレッジを使った質問応答を許可します。</param>
/// <param name="AllowTransfer">回線と部署の条件を満たす場合に部署転送を許可します。</param>
/// <param name="Notify">メール報告の設定。既定はオンです。</param>
/// <param name="Email">報告先のメールアドレス。空欄の場合は送信しません。</param>
public sealed record ForwardingRules(bool AllowQa, bool AllowTransfer, bool Notify = true, string Email = "");
