using System.Runtime.CompilerServices;
using System.Text.Json;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>
/// 着信を起点とした通話履歴の操作を集約します。AI の再接続や部署転送のたびに別の着信を作る必要がありません。
/// </summary>
/// <param name="records">複数の処理が更新する通話履歴のストア。</param>
/// <param name="options">録音先の構成。未指定の場合は音声を保存しません。</param>
public sealed class Calls(IRecords records, PhoneOptions? options = null)
{
    private ConsoleSession? console;

    /// <summary>Gets a value indicating whether 録音先が構成されているかどうか。</summary>
    internal bool RecordingConfigured => options?.RecordingConfigured == true;

    /// <summary>Gets the running test. テストの分析をプロセス内だけに保持するために使います。</summary>
    internal ConsoleSession? ActiveTest => Volatile.Read(ref console);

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
        var (person, rules) = settings.Settings.Resolve(number);
        return records.Update<CallRecord>(
            "call",
            id,
            old => old ?? new(id, from, DateTimeOffset.UtcNow, settings.Id, settings.KnowledgeVersion)
            {
                ForwardedFrom = number,
                PersonName = person?.Name,
                AnalysisState = "pending",
                MailState = rules.Notify && !string.IsNullOrWhiteSpace(rules.Email) ? "pending" : null,
                RetentionDays = settings.Settings.RetentionDays,
                Record = settings.Settings.Record && RecordingConfigured,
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

    /// <summary>外部操作を受け付ける直前に担当権を確認します。</summary>
    /// <param name="id">元の履歴キー。</param>
    /// <param name="attempt">認証済みの試行。</param>
    /// <param name="ct">読み取り期限。</param>
    /// <returns>転送予約の条件に使える現在の世代。失効時は空。</returns>
    internal async Task<string?> OwnedGeneration(string id, string attempt, CancellationToken ct)
    {
        if (CallProviders.LeaseKind(id) is not { } kind)
        {
            return null;
        }

        var lease = await records.Read<MediaLease>(kind, id, ct);
        return lease is { Phase: "active" } && lease.Attempt == attempt && lease.Due > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            ? lease.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    /// <summary>履歴画面がストアのページングに対応している場合に使用します。</summary>
    /// <returns>ローカルファイルの場合は空。</returns>
    internal CosmosRecords? HistoryStore() => records as CosmosRecords;

    /// <summary>定期実行する処理で終了済みの全通話を毎回転送しないよう、保存先で候補を絞ります。</summary>
    /// <param name="condition">アプリ内の固定 SQL 条件。利用者の入力は渡しません。</param>
    /// <param name="ct">読み取りの中断。</param>
    /// <returns>ローカルでは後段で絞り込むため全件を返します。</returns>
    internal IAsyncEnumerable<CallRecord> Candidates(string condition, CancellationToken ct) =>
        records is CosmosRecords cosmos
            ? cosmos.Query<CallRecord>("call", new Microsoft.Azure.Cosmos.QueryDefinition("SELECT c.data FROM c WHERE " + condition), ct)
            : List(ct);

    /// <summary>履歴を作らずに、会話テストをライブ監視だけに表示します。</summary>
    /// <param name="publication">開始時の応対設定。</param>
    /// <returns>接続失敗や終了時に破棄すると表示を取り除くセッション。</returns>
    internal ConsoleSession BeginConsole(Publication publication)
    {
        var session = new ConsoleSession(this, publication);
        Volatile.Write(ref console, session);
        return session;
    }

    /// <summary>管理画面の初期取得と更新通知で同じ通話を表示します。</summary>
    /// <param name="ct">一覧取得を中止するためのトークン。</param>
    /// <returns>進行中の受電と、このプロセスで実行中の会話テスト。</returns>
    internal async IAsyncEnumerable<CallRecord> Live([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var call in Candidates("IS_NULL(c.data.ended)", ct))
        {
            if (call.Ended is null)
            {
                yield return call;
            }
        }

        if (Volatile.Read(ref console) is { } session)
        {
            yield return session.Current;
        }
    }

    /// <summary>会話テストの受信処理から、閲覧者に一貫した状態を渡します。</summary>
    /// <param name="owner">テストの表示先。</param>
    /// <param name="publication">会話中の設定版。</param>
    internal sealed class ConsoleSession(Calls owner, Publication publication) : IDisposable
    {
        private volatile CallRecord current = new($"console-{Guid.NewGuid():N}", "AI 会話テスト", DateTimeOffset.UtcNow, publication.Id, publication.KnowledgeVersion)
        {
            Record = false,
        };

        /// <summary>Gets the current live snapshot.</summary>
        /// <remarks>読み取り中の表示が変わらないように、更新時は新しいレコードに置き換えます。</remarks>
        internal CallRecord Current => current;

        /// <summary>Gets or sets the in-memory analysis. 終了時にセッションと一緒に破棄します。</summary>
        internal CallInsights? Analysis { get; set; }

        /// <summary>Gets or sets the next retry time. 推論障害時の連続送信を抑えます。</summary>
        internal DateTimeOffset RetryAfter { get; set; }

        /// <inheritdoc/>
        public void Dispose() => Interlocked.CompareExchange(ref owner.console, null, this);

        /// <summary>音声デバイスの準備ができた時点で応答中に切り替えます。</summary>
        internal void Connected()
        {
            var now = DateTimeOffset.UtcNow;
            current = current with { Status = "answering", Updated = now, AiSessions = [new(current.Id, now)] };
        }

        /// <summary>音声や関数の引数は保持せず、話者別の発話だけを実通話と同じ規則で結合します。</summary>
        /// <param name="message">音声セッションから届いた文字起こしの断片。</param>
        internal void Transcript(JsonElement message)
        {
            var text = message.Text("delta");
            if (text.Length == 0)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var start = current.AiSessions[0].Started;
            var fallback = (int)(now - start).TotalMilliseconds;
            var at = start.AddMilliseconds(message.Integer("start_ms", fallback));
            var until = start.AddMilliseconds(message.Integer("end_ms", fallback));
            var speaker = message.Text("type") == "session.input_transcript.delta" ? "caller" : "assistant";
            current = current with
            {
                Updated = now,
                Transcripts = RecordingWriter.Merge(current.Transcripts, [new(current.Id, speaker, at, until, text)]),
            };
        }
    }
}
