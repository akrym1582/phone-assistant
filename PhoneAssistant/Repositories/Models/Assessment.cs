namespace PhoneAssistant.Models;

/// <summary>取得できた会話に基づく参考情報。</summary>
/// <param name="Risk">被害の可能性が高・中・低または情報不足。</param>
/// <param name="Reason">発言に基づく理由。</param>
/// <param name="Advice">推奨する対応。</param>
/// <param name="Summary">用件の要約。</param>
/// <param name="Caller">会社名と氏名。</param>
/// <param name="Callback">折り返しの要否と連絡先と希望時間。</param>
public sealed record Assessment(
    string Risk,
    string Reason,
    string Advice,
    string Summary,
    string Caller,
    string Callback);
