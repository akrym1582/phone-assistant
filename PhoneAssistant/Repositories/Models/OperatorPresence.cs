namespace PhoneAssistant.Models;

/// <summary>待機と電話所有をプロセス単位で更新します。消失後は自動で無効になります。</summary>
/// <param name="Instance">起動ごとに異なる識別子。</param>
/// <param name="Users">受話可能な利用者。</param>
/// <param name="Calls">担当中の着信と回線側世代。</param>
/// <param name="Expires">最終更新が有効な期限。</param>
internal sealed record OperatorPresence(string Instance, string[] Users, Dictionary<string, string?> Calls, DateTimeOffset Expires);
