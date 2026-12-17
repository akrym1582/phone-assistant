namespace PhoneAssistant.Models;

/// <summary>
/// 録音や応対が途切れた理由を履歴に残します。発信者との回線が続いている場合は、その後の AI セッションも同じ通話で追えます。
/// </summary>
/// <param name="Segment">影響を受けた録音区間の識別子。</param>
/// <param name="Connection">Twilio、AzureLive、保存処理など、問題が生じた箇所。</param>
/// <param name="At">切断や保存失敗を検知した時刻。</param>
/// <param name="Reason">運用者が欠落の原因を判断できる情報。</param>
public sealed record Disconnect(string Segment, string Connection, DateTimeOffset At, string Reason);
