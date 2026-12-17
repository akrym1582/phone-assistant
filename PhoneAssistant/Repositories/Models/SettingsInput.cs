namespace PhoneAssistant.Models;

/// <summary>
/// 管理画面からひとまとまりで公開する運用設定です。公開時に検証し、進行中の通話は着信時の版を参照し続けます。
/// </summary>
/// <param name="PromptsYaml">口調、挨拶、転送、回答がない場合の方針を記載した YAML。</param>
/// <param name="KnowledgeCsv">AI が根拠として検索する UTF-8 の質問と回答。</param>
/// <param name="Departments">転送の判断に使う部署の設定。</param>
/// <param name="Notice">録音を有効にしたとき着信直後に Twilio が読み上げる案内。</param>
/// <param name="Hours">受電を受け付ける時間帯。</param>
/// <param name="ClosedMessage">営業時間外に発信者へ読み上げる案内。</param>
/// <param name="Record">AI 応答区間の音声を保存するかどうか。</param>
/// <param name="RetentionDays">着信日から通話データを保持する日数。</param>
/// <param name="SegmentSeconds">録音を永続化する間隔。短いほど途中切断で失う範囲を抑えやすくなります。</param>
public sealed record SettingsInput(
    string PromptsYaml, string KnowledgeCsv, Department[] Departments, string Notice,
    OfficeHours Hours, string ClosedMessage, bool Record, int RetentionDays, int SegmentSeconds)
{
    /// <summary>Gets the People value.</summary>
    /// <remarks>未登録なら共通応対のみ。</remarks>
    public Person[] People { get; init; } = [];

    /// <summary>Gets the rules for an unidentified forwarding number.</summary>
    /// <remarks>未設定の場合は質問応答のみ許可し、個人設定が一件もなければ部署転送も許可します。</remarks>
    public ForwardingRules? UnknownForwarder { get; init; }

    /// <summary>Gets the allowed callers.</summary>
    /// <remarks>空なら拒否対象以外をすべて受け付けます。</remarks>
    public string[] AllowedNumbers { get; init; } = [];

    /// <summary>Gets the blocked callers.</summary>
    /// <remarks>応答前に拒否する発信元です。</remarks>
    public string[] BlockedNumbers { get; init; } = [];

    /// <summary>Gets the closure periods.</summary>
    /// <remarks>営業時間と同じタイムゾーンで判定します。</remarks>
    public Closure[] Closures { get; init; } = [];

    /// <summary>着信時の公開版で有効な個人設定を優先し、不一致なら転送元不明時の設定を選びます。</summary>
    /// <param name="number">正規化した転送元番号。発信者番号で補完しません。</param>
    /// <returns>担当者と有効な応対条件。転送元が不明な場合は担当者を空にします。</returns>
    internal (Person? Person, ForwardingRules Rules) Resolve(string? number)
    {
        var person = People.FirstOrDefault(p => p.Enabled && p.Number == number);
        return person == null
            ? (null, UnknownForwarder ?? new(true, People.Length == 0, false, string.Empty))
            : (person, new(person.AllowQa, person.AllowTransfer, person.Notify, person.Email));
    }
}
