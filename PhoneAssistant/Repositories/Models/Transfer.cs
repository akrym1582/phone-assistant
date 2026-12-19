namespace PhoneAssistant.Models;

/// <summary>
/// 部署へ電話をつなごうとした一回分の記録です。発信者との元の通話と、部署側の応答や終了を区別して保存します。
/// </summary>
/// <param name="Id">コールバックをこの試行に結びつける識別子。</param>
/// <param name="Delegation">転送を判断した GPT-Live の委任識別子。</param>
/// <param name="ToolCall">同じ転送要求の再送を区別する関数呼び出しの識別子。</param>
/// <param name="DepartmentId">公開版で転送先を照合した部署 ID。</param>
/// <param name="Name">転送時点での部署名。</param>
/// <param name="Number">転送時点での宛先番号。</param>
/// <param name="Purpose">話中や不応答で AI に戻った場合にも引き継ぐ用件。</param>
/// <param name="Started">転送を要求した時刻。</param>
/// <param name="Result">呼び出し中、応答、不通などを表す現在または最終の状態。</param>
/// <param name="Ended">転送の結果が確定した時刻。</param>
/// <param name="Answered">部署側が電話に出たことを確認した時刻。</param>
/// <param name="OperatorId">ブラウザーで応答した担当者の登録用 ID。</param>
public sealed record Transfer(string Id, string Delegation, string ToolCall, string DepartmentId, string Name, string Number,
    string Purpose, DateTimeOffset Started, string Result, DateTimeOffset? Ended = null, DateTimeOffset? Answered = null, string? OperatorId = null)
{
    /// <summary>Gets the per-attempt SDK destination. サーバーが割り当てた受信専用識別子。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WebIdentity { get; init; }

    /// <summary>Gets a value indicating whether 終話ボタンで正常終了を要求済みです。</summary>
    public bool HangupRequested { get; init; }

    /// <summary>Gets the NTT transfer state. 他回線と旧履歴では空です。</summary>
    public NttAttempt? Ntt { get; init; }
}
