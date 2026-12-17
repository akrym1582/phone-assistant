using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>着信履歴の識別子で操作先を選び、不明な回線への発信を防ぎます。</summary>
/// <param name="phone">Twilio の通話制御。</param>
/// <param name="updates">Twilio の更新要求。</param>
/// <param name="ntt">NTT CPaaS の通話制御。未登録なら NTT の操作は無効です。</param>
public sealed class CallProviders(Telephony phone, ITwilioUpdates updates, NttCpaas? ntt = null)
{
    private readonly TwilioTransferProvider twilio = new(phone, updates);
    private readonly NttTransferProvider? conference = ntt == null ? null : new(ntt);

    /// <summary>履歴の識別子に対応する回線。</summary>
    private enum Line
    {
        /// <summary>操作対象外。</summary>
        Unknown,

        /// <summary>Twilio の着信。</summary>
        Twilio,

        /// <summary>NTT CPaaS の着信。</summary>
        Ntt,
    }

    /// <summary>音声接続の所有者を照合する制御文書の種別を選びます。</summary>
    /// <param name="id">着信履歴のキー。</param>
    /// <returns>対象回線の保存先。不明な場合は空。</returns>
    internal static string? LeaseKind(string id) =>
        Identify(id) switch
        {
            Line.Twilio => TwilioRecovery.Kind,
            Line.Ntt => NttRecovery.Kind,
            _ => null,
        };

    /// <summary>電話履歴の識別子を検証し、テスト用の通話を除きます。</summary>
    /// <param name="id">管理画面や通知で受け取った履歴キー。</param>
    /// <returns>対応する回線の形式に一致する場合は真。</returns>
    internal static bool IsCallId(string id) => Identify(id) != Line.Unknown;

    /// <summary>手動介入と障害時の引き取りに共通する回線の許可条件を確認します。</summary>
    /// <param name="id">着信履歴のキー。</param>
    /// <param name="center">現在の業務機能設定。</param>
    /// <returns>回線でブラウザー受電が許可されている場合は真。</returns>
    internal static bool AllowsOperator(string id, CenterSettings center) =>
        Identify(id) switch
        {
            Line.Twilio => true,
            Line.Ntt => center.Has("nttTakeover"),
            _ => false,
        };

    /// <summary>候補提示、発信、切断で同じ回線を使います。</summary>
    /// <param name="id">着信履歴のキー。</param>
    /// <returns>該当する操作先。未対応の識別子では空。</returns>
    internal ITransferProvider? For(string id) =>
        Identify(id) switch
        {
            Line.Twilio => twilio,
            Line.Ntt => conference,
            _ => null,
        };

    private static Line Identify(string id) =>
        Telephony.IsCallId(id) ? Line.Twilio : NttCpaas.IsHistoryId(id) ? Line.Ntt : Line.Unknown;
}
