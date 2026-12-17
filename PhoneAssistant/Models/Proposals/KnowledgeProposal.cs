namespace PhoneAssistant.Models;

/// <summary>公開中の設定を変更せず編集者だけが審査できる改善案です。</summary>
/// <param name="Id">部署・言語・意図の固定キー。</param>
/// <param name="Version">審査の競合検出。</param>
/// <param name="Kind">変更の提案区分。</param>
/// <param name="Status">審査結果。</param>
/// <param name="Department">担当部署。</param>
/// <param name="Language">通話言語。</param>
/// <param name="Question">定型化した質問または人による修正。</param>
/// <param name="Answer">人が入力するまで空。</param>
/// <param name="Existing">参照された現行の資料。</param>
/// <param name="Count">未解決の通話数。</param>
/// <param name="Total">同じ意図での通話数。</param>
/// <param name="Last">最終発生日時。</param>
/// <param name="Reasons">問題の分類。</param>
/// <param name="Evidence">原通話の参照先。</param>
/// <param name="Before">改善版の公開前。</param>
/// <param name="After">改善版の公開後。</param>
/// <param name="Urgent">重大な誤案内の疑い。</param>
/// <param name="TargetId">審査で選択したナレッジ。</param>
/// <param name="ScenarioYaml">審査時に使用した検索試験。</param>
public sealed record KnowledgeProposal(
    string Id, int Version, string Kind, string Status, string Department, string Language,
    string Question, string Answer, Knowledge[] Existing, int Count, int Total, DateTimeOffset Last,
    string[] Reasons, ProposalEvidence[] Evidence, ProposalMeasure Before, ProposalMeasure After,
    bool Urgent, string TargetId, string ScenarioYaml);
