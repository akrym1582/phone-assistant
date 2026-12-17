namespace PhoneAssistant.Models;

/// <summary>アプリ間で音声を合流させる専用の内部中継先です。</summary>
public sealed partial class PhoneOptions
{
    /// <summary>Gets the relay endpoints. 全台で同じ順序の個別 WSS エンドポイントを指定します。</summary>
    public string[] OperatorRelayUrls { get; init; } = [];

    /// <summary>Gets the signing key. アプリと中継機だけが共有する32バイト以上の乱数の Base64 値です。</summary>
    public string OperatorRelayKey { get; init; } = string.Empty;
}
