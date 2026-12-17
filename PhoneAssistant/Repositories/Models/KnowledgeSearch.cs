namespace PhoneAssistant.Models;

/// <summary>検索文を保存せず候補と回答採用を区別します。</summary>
/// <param name="Key">重複した関数要求の除外用キー。</param>
/// <param name="PublicationId">検索資料の公開版。</param>
/// <param name="At">検索時刻。</param>
/// <param name="Intent">匿名化した意図名。</param>
/// <param name="Candidates">返却した候補。</param>
/// <param name="Used">回答に採用したという関数報告。</param>
internal sealed record KnowledgeSearch(string Key, string PublicationId, DateTimeOffset At, string Intent, string[] Candidates, string[] Used);
