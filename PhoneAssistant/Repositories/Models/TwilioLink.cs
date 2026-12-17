namespace PhoneAssistant.Models;

/// <summary>着信と同じ文書で更新し、再接続と部署転送が同時に成立しないようにします。</summary>
/// <param name="Generation">同一着信で新しい接続を発行するたびに増える番号。</param>
/// <param name="Attempt">署名付きの復旧通知と接続を対応付ける識別子。</param>
/// <param name="Until">未使用の接続を受け付ける期限。</param>
/// <param name="Transfer">部署が不通だった場合に限り、その転送の識別子。</param>
/// <param name="Lost">連続する障害の最初の検出時刻。</param>
/// <param name="Retries">今回の障害で発行した再接続の回数。</param>
public sealed record TwilioLink(int Generation, string Attempt, DateTimeOffset Until, string? Transfer,
    DateTimeOffset? Lost = null, int Retries = 0)
{
    /// <summary>別の世代や着信では同じ署名を使えないようにします。</summary>
    /// <param name="id">元の着信。</param>
    /// <returns>署名対象の文字列。</returns>
    internal string Key(string id) => FormattableString.Invariant($"{id}:{Generation}:{Attempt}:{Until.ToUnixTimeMilliseconds()}");
}
