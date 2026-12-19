using System.Text.Json.Serialization;

namespace PhoneAssistant.Models;

/// <summary>
/// 一回の着信に対する通話履歴です。部署への転送から戻った場合も元の履歴に追記し、別の着信として数えません。
/// </summary>
/// <param name="Id">Twilio から通知される元の通話の CallSid。</param>
/// <param name="From">着信時に Twilio が通知した発信元。</param>
/// <param name="Started">最初の着信を記録した時刻。</param>
/// <param name="PublicationId">この通話で使い続ける設定版。</param>
/// <param name="KnowledgeVersion">この通話で検索対象としたナレッジの版。</param>
public sealed record CallRecord(string Id, string From, DateTimeOffset Started, string PublicationId, string KnowledgeVersion)
{
    /// <summary>Gets the Twilio connection ticket. 同じ着信への古い音声接続や通知を識別します。</summary>
    public TwilioLink? Twilio { get; init; }

    /// <summary>Gets the current media generation. 保存元の接続を照合するためだけに使用します。</summary>
    [JsonIgnore]
    public string? MediaGeneration => Ntt?.Generation ?? Twilio?.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Gets the conference link. 受電番号や履歴キーとは別に会議と AI 通話の生の ID を保持します。</summary>
    public NttLink? Ntt { get; init; }

    /// <summary>Gets the ForwardedFrom value.</summary>
    /// <remarks>取得できた転送元番号。</remarks>
    public string? ForwardedFrom { get; init; }

    /// <summary>Gets the PersonName value.</summary>
    /// <remarks>着信時に一致した担当者。</remarks>
    public string? PersonName { get; init; }

    /// <summary>Gets the Assessment value.</summary>
    /// <remarks>評価が完了した場合の結果。</remarks>
    public Assessment? Assessment { get; init; }

    /// <summary>Gets the AnalysisState value.</summary>
    /// <remarks>旧記録では未設定の分析状態。</remarks>
    public string? AnalysisState { get; init; }

    /// <summary>Gets the MailState value.</summary>
    /// <remarks>送信対象のときの処理状態。</remarks>
    public string? MailState { get; init; }

    /// <summary>Gets the ReviewAfter value.</summary>
    /// <remarks>再試行または処理権の期限。</remarks>
    public DateTimeOffset? ReviewAfter { get; init; }

    /// <summary>Gets the ReviewId value.</summary>
    /// <remarks>同時処理を防ぐ識別子。</remarks>
    public string? ReviewId { get; init; }

    /// <summary>Gets the email operation identifier.</summary>
    /// <remarks>送信開始時に記録し、応答が途切れても再送を防ぎます。</remarks>
    public string? MailOperation { get; init; }

    /// <summary>Gets the Attempts value.</summary>
    /// <remarks>現在の処理の試行回数。</remarks>
    public int Attempts { get; init; }

    /// <summary>
    /// Gets the last known stage of the call.
    /// </summary>
    /// <remarks>
    /// 通話が接続中、応答中、転送中、終了などのどの段階にあるかを取得します。
    /// </remarks>
    public string Status { get; init; } = "starting";

    /// <summary>
    /// Gets the time the whole call ended, if known.
    /// </summary>
    /// <remarks>
    /// 通話全体が終わった時刻を取得します。AI から部署へ接続を切り替えただけの場合は空のままです。
    /// </remarks>
    public DateTimeOffset? Ended { get; init; }

    /// <summary>
    /// Gets the timestamp of the most recent history change.
    /// </summary>
    /// <remarks>
    /// 履歴を最後に変更した時刻を取得します。ライブ表示の更新検知や、終了通知が来なかった履歴の回収に使います。
    /// </remarks>
    public DateTimeOffset Updated { get; init; } = Started;

    /// <summary>
    /// Gets the number of days to retain this call.
    /// </summary>
    /// <remarks>
    /// この着信のデータを保持する日数を取得します。着信時点の運用設定が適用されます。
    /// </remarks>
    public int RetentionDays { get; init; } = 30;

    /// <summary>
    /// Gets a value indicating whether the AI audio should be recorded.
    /// </summary>
    /// <remarks>
    /// この通話の AI 応答中に録音が許可されているかどうかを取得します。
    /// </remarks>
    public bool Record { get; init; } = true;

    /// <summary>
    /// Gets the conversation transcribed so far.
    /// </summary>
    /// <remarks>
    /// 発信者と AI の発話を時刻付きで取得します。複数回接続した場合は発話が属するセッションを識別できます。
    /// </remarks>
    public Transcript[] Transcripts { get; init; } = [];

    /// <summary>
    /// Gets the interruptions associated with this call.
    /// </summary>
    /// <remarks>
    /// 録音やセッションの状態を説明する切断の履歴を取得します。部分録音の理由を調べる際に使います。
    /// </remarks>
    public Disconnect[] Disconnects { get; init; } = [];

    /// <summary>
    /// Gets the Twilio recording intervals.
    /// </summary>
    /// <remarks>
    /// Twilio の音声接続ごとの録音区間を取得します。再生ファイルもこの区間ごとに作られます。
    /// </remarks>
    public AudioSegment[] Segments { get; init; } = [];

    /// <summary>
    /// Gets the AzureLive sessions opened during the call.
    /// </summary>
    /// <remarks>
    /// 一つの着信で開いた AzureLive セッションを取得します。発信者側の回線が同じでも AI の再接続は区別します。
    /// </remarks>
    public AudioSegment[] AiSessions { get; init; } = [];

    /// <summary>
    /// Gets the attempts to reach a department.
    /// </summary>
    /// <remarks>
    /// 部署への転送とその結果を時系列で取得します。話中で戻って再試行した場合も以前の結果を追えます。
    /// </remarks>
    public Transfer[] Transfers { get; init; } = [];

    /// <summary>
    /// Gets the knowledge entries used in answers.
    /// </summary>
    /// <remarks>
    /// AI が回答に採用したナレッジ ID を取得します。検索候補に出ただけの資料は含めません。
    /// </remarks>
    public string[] KnowledgeIds { get; init; } = [];

    /// <summary>
    /// Gets the timing of missing, saved, or confirmed audio.
    /// </summary>
    /// <remarks>
    /// 録音の欠落と AI 音声の再生確認を時刻で切り分けた結果を取得します。
    /// </remarks>
    public TimeRange[] Ranges { get; init; } = [];

    /// <summary>
    /// Gets a value indicating whether recording recovery is finished.
    /// </summary>
    /// <remarks>
    /// 録音の復元処理が終わったかどうかを取得します。個別に再生できるかどうかは区間ごとの状態を確認します。
    /// </remarks>
    public bool RecordingReady { get; init; }

    /// <summary>
    /// Gets a value indicating whether the call contains audio intervals that need review.
    /// </summary>
    /// <remarks>
    /// 切断や欠落などのため、録音を確認するときに注意すべき区間があるかどうかを取得します。
    /// </remarks>
    public bool Partial { get; init; }

    /// <summary>
    /// Gets the last committed batch for each recording segment.
    /// </summary>
    /// <remarks>
    /// 録音区間ごとに通話履歴へ反映済みのバッチ番号を取得します。保存に失敗して再試行したとき、同じ発話を重複して連結しないために使います。
    /// </remarks>
    public Dictionary<string, int> DurableBatches { get; init; } = [];

    /// <summary>
    /// Gets the final usage reports from closed AzureLive sessions.
    /// </summary>
    /// <remarks>
    /// 正常に閉じた AzureLive セッションから得た最終使用量を取得します。後からサービス側の利用量と照合できます。
    /// </remarks>
    public string[] FinalUsage { get; init; } = [];

    /// <summary>
    /// Gets the remaining Cosmos DB lifetime in seconds.
    /// </summary>
    /// <remarks>
    /// Cosmos DB がこの文書を残す秒数を取得します。文書の更新後も、期限は着信を起点とした同じ日付になります。
    /// </remarks>
    [JsonPropertyName("ttl")]
    public int TimeToLive => Math.Max(1, (int)Math.Min(int.MaxValue, (Started.AddDays(RetentionDays) - DateTimeOffset.UtcNow).TotalSeconds));

    /// <summary>Gets a value indicating whether 復元時に初めて部分録音と判定されたかどうか。</summary>
    /// <remarks>未着の断片が届いたら再判定します。既存の履歴や通話中の切断による部分録音は保持します。</remarks>
    [JsonInclude]
    internal bool PartialFromRecovery { get; init; }

    /// <summary>Gets the search evidence. 資料を提示しただけの場合と採用が報告された場合を区別します。</summary>
    [JsonInclude]
    internal KnowledgeSearch[] KnowledgeSearches { get; init; } = [];

    /// <summary>Gets the transcript version. 通話 ID と組み合わせて非公開 Blob の JSON を読み出します。</summary>
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal string? TranscriptVersion { get; init; }

    /// <summary>録音や文字起こしの更新前に開始した分析を無効化し、送信開始済みのメールは結果だけ待ちます。</summary>
    /// <returns>分析対象外の履歴とメールの送信状態を保った通話履歴。</returns>
    internal CallRecord RefreshAnalysis() => AnalysisState is null ? this : this with
    {
        Assessment = null,
        AnalysisState = "pending",
        ReviewId = MailState == "checking" && MailOperation == ReviewId ? ReviewId : null,
        ReviewAfter = MailState == "checking" && MailOperation == ReviewId ? ReviewAfter : null,
        Attempts = 0,
    };
}
