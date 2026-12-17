namespace PhoneAssistant.Models;

/// <summary>評価対象がある区間だけを採点します。</summary>
/// <param name="Speaker">応対者。</param>
/// <param name="Score">換算点。</param>
/// <param name="Points">各項目の得点。対象外は空。</param>
/// <param name="Feedback">根拠と改善案。</param>
public sealed record QualityGrade(string Speaker, int Score, int?[] Points, string Feedback);
