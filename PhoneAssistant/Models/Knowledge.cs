namespace PhoneAssistant.Models;

/// <summary>
/// 公開 CSV の一行を表す回答資料です。用件に合う候補を探すときの語と、相手に案内する内容を分けて持ちます。
/// </summary>
/// <param name="Id">履歴との照合に使う一意の識別子。</param>
/// <param name="Category">請求や手続きなど、検索の手掛かりになる分類。</param>
/// <param name="Question">想定される問い合わせの文面。</param>
/// <param name="Answer">利用者へ実際に案内できる回答。</param>
/// <param name="Keywords">表記や呼び方が違う問い合わせも拾うための関連語。</param>
public sealed record Knowledge(string Id, string Category, string Question, string Answer, string Keywords);
