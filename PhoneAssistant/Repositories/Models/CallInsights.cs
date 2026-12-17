namespace PhoneAssistant.Models;

/// <summary>会話中の提案と終話後の評価です。引用や翻訳は通話と同時に失効します。</summary>
/// <param name="Id">通話 ID。</param>
/// <param name="Started">着信日時。</param>
/// <param name="Expires">受電履歴の保持期限。</param>
/// <param name="Updated">最終分析日時。</param>
/// <param name="Live">途中結果かどうか。</param>
/// <param name="Severe">緊急対応語を検出した場合は真。</param>
/// <param name="Risk">根拠のあるリスク評価。</param>
/// <param name="Reason">リスクの根拠。</param>
/// <param name="Summary">用件。</param>
/// <param name="Emotion">推定傾向と根拠。</param>
/// <param name="Language">使用言語。</param>
/// <param name="Translation">日本語訳。</param>
/// <param name="Category">用件分類。</param>
/// <param name="Resolution">解決状況。</param>
/// <param name="Urgency">緊急度。</param>
/// <param name="Quality">応対区間別の評価。</param>
/// <param name="Gaps">ナレッジに不足する質問。</param>
/// <param name="Tasks">根拠を照合済みの対応事項。</param>
/// <param name="Suggestion">確認事項と回答案。</param>
/// <param name="References">根拠となるナレッジ。</param>
/// <param name="Hash">重複分析を防ぐ発言の識別子。</param>
public sealed record CallInsights(
    string Id, DateTimeOffset Started, DateTimeOffset Expires, DateTimeOffset Updated,
    bool Live, bool Severe, string Risk, string Reason, string Summary, string Emotion,
    string Language, string Translation, string Category, string Resolution, string Urgency,
    QualityGrade[] Quality, string[] Gaps, Commitment[] Tasks, string Suggestion, Knowledge[] References, string Hash)
{
    /// <summary>Gets the evidence for the caller's emotion. 発信者の言葉から読み取れる根拠だけを表示します。</summary>
    public string EmotionReason { get; init; } = string.Empty;

    /// <summary>Gets the preceding estimate. 直前の分析と異なる場合にだけ比較用に保持します。</summary>
    public string? PreviousEmotion { get; init; }
}
