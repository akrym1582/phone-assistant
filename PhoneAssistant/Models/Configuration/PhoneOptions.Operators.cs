namespace PhoneAssistant.Models;

/// <summary>複数台で受電を共有するための明示的な切り替えです。</summary>
public sealed partial class PhoneOptions
{
    /// <summary>Gets or sets a value indicating whether Twilio ブラウザー着信を許可します。</summary>
    public bool TwilioWebRtcEnabled { get; set; }

    /// <summary>Gets or sets a value indicating whether NTT の契約で WebRTC を利用します。</summary>
    public bool NttCpaasWebRtcEnabled { get; set; }

    /// <summary>Gets or sets the signing key SID. Voice SDK 受信用です。</summary>
    public string TwilioApiKeySid { get; set; } = string.Empty;

    /// <summary>Gets or sets the signing secret. サーバー内でのみ使います。</summary>
    public string TwilioApiKeySecret { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether to stop new assignments.</summary>
    /// <remarks>縮退前に新しい受話要求の追加だけを止めます。</remarks>
    public bool OperatorDrain { get; set; }

    /// <summary>Gets or sets the local test operator. 開発用のテスト認証を有効にしたときだけ起動時に設定します。</summary>
    internal string? TestOperatorId { get; set; }

    /// <summary>Gets a value indicating whether WebRTC 受電を有効にします。</summary>
    internal bool TwilioWebReady => TwilioWebRtcEnabled && !string.IsNullOrWhiteSpace(TwilioApiKeySid) && !string.IsNullOrWhiteSpace(TwilioApiKeySecret);

    /// <summary>着信元の契約に合わせて受電設定を取得します。</summary>
    /// <param name="call">履歴キー。</param>
    /// <returns>設定がオンなら真。</returns>
    internal bool WebEnabled(string call) => Services.NttCpaas.IsHistoryId(call) ? NttCpaasWebRtcEnabled : TwilioWebRtcEnabled;
}
