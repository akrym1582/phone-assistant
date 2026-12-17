namespace PhoneAssistant.Models;

/// <summary>受電者の個人情報を含めず、事象ごとに既読とメールの送信状態を保持します。</summary>
/// <param name="Id">再処理で同じ事象を作らないための固定キー。</param>
/// <param name="Created">初回検知時刻。</param>
/// <param name="Title">管理画面とメールに表示する定型の理由。</param>
/// <param name="CallId">受電履歴の識別子。</param>
/// <param name="CaseId">案件がなければ空。</param>
/// <param name="ReadBy">既読にした利用者の識別子。</param>
/// <param name="Recipient">メールの宛先。API では返しません。</param>
/// <param name="State">送信結果または次の処理。</param>
/// <param name="Attempt">試行回数。</param>
/// <param name="RetryAt">再試行または送信結果確認の時刻。</param>
/// <param name="Operation">多重送信を防ぐ処理権。</param>
public sealed record NotificationRecord(
    string Id, DateTimeOffset Created, string Title, string CallId, string? CaseId, string[] ReadBy,
    string? Recipient, string State, int Attempt = 0, DateTimeOffset? RetryAt = null, string? Operation = null);
