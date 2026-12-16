using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>
/// 着信を起点とした通話履歴の操作を集約します。AI の再接続や部署転送のたびに別の着信を作る必要がありません。
/// </summary>
/// <param name="records">複数の処理が更新する通話履歴のストア。</param>
public sealed class Calls(IRecords records)
{
    /// <summary>
    /// 着信を登録し、参照する公開版と録音条件を固定します。同じ Twilio 通知が再送された場合は、すでにある一件を使います。
    /// </summary>
    /// <param name="id">元の着信の CallSid。</param>
    /// <param name="from">着信時の発信元番号。</param>
    /// <param name="settings">着信時に有効だった公開設定。</param>
    /// <param name="ct">履歴登録を中止するためのトークン。</param>
    /// <param name="forwardedFrom">転送元が通知されなければ共通設定を使います。</param>
    /// <returns>新規作成した履歴または同じ着信の既存履歴。</returns>
    public Task<CallRecord> Start(string id, string from, Publication settings, CancellationToken ct, string? forwardedFrom = null)
    {
        var number = SettingsService.NormalizeNumber(forwardedFrom);
        var person = settings.Settings.People.FirstOrDefault(p => p.Enabled && p.Number == number);
        return records.Update<CallRecord>(
            "call",
            id,
            old => old ?? new(id, from, DateTimeOffset.UtcNow, settings.Id, settings.KnowledgeVersion)
            {
                ForwardedFrom = number,
                PersonName = person?.Name,
                AnalysisState = "pending",
                MailState = person?.Notify == true ? "pending" : null,
                RetentionDays = settings.Settings.RetentionDays,
                Record = settings.Settings.Record,
            },
            ct);
    }

    /// <summary>
    /// CallSid を使って、ライブ監視やコールバック処理の対象となる通話を参照します。
    /// </summary>
    /// <param name="id">元の着信の CallSid。</param>
    /// <param name="ct">読み取りを中止するためのトークン。</param>
    /// <returns>対象の履歴。まだ着信を登録していなければ空です。</returns>
    public Task<CallRecord?> Get(string id, CancellationToken ct) => records.Read<CallRecord>("call", id, ct);

    /// <summary>
    /// 監視、履歴、録音の回収に必要な全通話を列挙します。各用途に必要な時刻や状態の条件は呼び出し側が判定します。
    /// </summary>
    /// <param name="ct">列挙を中止するためのトークン。</param>
    /// <returns>保存している通話履歴の非同期一覧。</returns>
    public IAsyncEnumerable<CallRecord> List(CancellationToken ct) => records.List<CallRecord>("call", ct);

    /// <summary>
    /// 通話履歴を更新し、ライブ監視が変更に気づけるよう更新時刻を記録します。変更関数は同時更新で再実行されることがあるため、外部への送信を含めないでください。
    /// </summary>
    /// <param name="id">更新対象となる元の着信の CallSid。</param>
    /// <param name="change">最新の履歴から変更後の履歴を作る関数。</param>
    /// <param name="ct">保存を中止するためのトークン。</param>
    /// <returns>更新後の通話履歴。</returns>
    /// <exception cref="InvalidOperationException">着信が登録されていない場合。</exception>
    public Task<CallRecord> Update(string id, Func<CallRecord, CallRecord> change, CancellationToken ct) =>
        records.Update<CallRecord>(
            "call",
            id,
            old =>
        {
            if (old is null)
            {
                throw new InvalidOperationException("Unknown call.");
            }

            var next = change(old);
            return ReferenceEquals(old, next) ? old : next with { Updated = DateTimeOffset.UtcNow };
        },
            ct);
}
