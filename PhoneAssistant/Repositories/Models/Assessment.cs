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
    string Callback)
{
    /// <summary>転送元不明の着信では AI の推定にかかわらず高リスクを維持します。</summary>
    /// <param name="analysis">取得済みの分析。着信直後や発話不足の場合は空。</param>
    /// <returns>転送元の確認が必要な理由と、取得できた要約を含む評価。</returns>
    internal static Assessment UnknownForwarder(Assessment? analysis)
    {
        const string reason = "転送元を特定できないため高リスクです。";
        return analysis is null
            ? new("高", reason, "転送元番号と個人設定を確認してください。", string.Empty, "不明", "不明")
            : analysis with { Risk = "高", Reason = reason + " 会話の分析：" + analysis.Reason };
    }
}
