using Twilio.TwiML;

namespace PhoneAssistant.Services;

/// <summary>
/// 進行中の電話を Twilio 側で別の動作へ切り替える境界です。二重転送のテストでは実番号へ発信せずに、この呼び出し回数を確認できます。
/// </summary>
public interface ITwilioUpdates
{
    /// <summary>
    /// 進行中の通話に新しい TwiML を適用します。元の通話を残しながら、部署への呼び出しへ移行できます。
    /// </summary>
    /// <param name="call">動作を変更する元の通話の CallSid。</param>
    /// <param name="response">次に Twilio が実行する TwiML。</param>
    /// <param name="ct">発信側が設定した委任の中止通知。</param>
    /// <returns>Twilio が更新要求に応答するまでのタスク。</returns>
    Task Update(string call, VoiceResponse response, CancellationToken ct);
}
