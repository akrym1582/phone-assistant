namespace PhoneAssistant.Models;

/// <summary>レビュー中の公開競合を検出し、変更後の資料を実際の検索処理に通します。</summary>
/// <param name="Id">改善案。</param>
/// <param name="Version">一覧の審査版。</param>
/// <param name="PublicationId">編集時の公開版。</param>
/// <param name="Status">採用、修正、保留、却下。</param>
/// <param name="Question">編集者の質問例。</param>
/// <param name="Answer">編集者の回答文。</param>
/// <param name="TargetId">変更する行。</param>
/// <param name="ScenarioYaml">転送を伴わない検索試験。</param>
/// <param name="DraftCsv">提案を反映した下書き全体。</param>
public sealed record ReviewProposal(
    string Id, int Version, string PublicationId, string Status, string Question, string Answer,
    string TargetId, string ScenarioYaml, string DraftCsv);
