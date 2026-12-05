namespace PhoneAssistant.Services;

/// <summary>
/// 1 サンプルの数値を何バイトでどう表現するかを示します。同じサンプルレートでも方式が異なれば相互に変換が必要です。
/// </summary>
public enum Codec
{
    /// <summary>
    /// 電話網で使われる μ-law 形式です。Twilio の音声で使い、無音を 0xFF で表せます。
    /// </summary>
    Pcmu,

    /// <summary>
    /// 電話網で使われる A-law 形式です。μ-law とはサンプルの符号化が異なります。
    /// </summary>
    Pcma,

    /// <summary>
    /// 1 サンプルをリトルエンディアンの符号付き 16 ビット整数で表す線形 PCM です。
    /// </summary>
    Pcm16,
}
