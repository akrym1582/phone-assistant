namespace PhoneAssistant.Services;

/// <summary>
/// 接続先と音声をやり取りするときの約束を表します。三つの値が一致するときだけ、受け取った音声を変換せずに中継できます。
/// </summary>
/// <param name="Codec">各サンプルのバイト表現。</param>
/// <param name="Rate">1 秒あたりのサンプル数。</param>
/// <param name="Channels">同じ時刻に並ぶチャンネル数。モノラルは 1 です。</param>
public sealed record AudioFormat(Codec Codec, int Rate, int Channels)
{
    /// <summary>
    /// Gets the format used by Twilio Media Streams.
    /// </summary>
    /// <remarks>
    /// Twilio の双方向 Media Streams で使う 8 kHz モノラル μ-law の形式を取得します。
    /// </remarks>
    public static AudioFormat Twilio { get; } = new(Codec.Pcmu, 8000, 1);

    /// <summary>
    /// Gets the encoded length of one sample in one channel.
    /// </summary>
    /// <remarks>
    /// 1 チャンネルの 1 サンプルが占めるバイト数を取得します。フレーム全体の幅を求める場合はチャンネル数も掛けます。
    /// </remarks>
    public int SampleBytes => Codec == Codec.Pcm16 ? 2 : 1;

    /// <summary>
    /// 接続先が宣言した音声形式を確認します。対応外の値を通すと正常な接続に見えても音声が壊れるため、中継開始時に検出します。
    /// </summary>
    /// <param name="encoding">接続先が通知した音声形式名。</param>
    /// <param name="rate">1 秒あたりのサンプル数。</param>
    /// <param name="channels">同じ時刻に並ぶチャンネル数。</param>
    /// <returns>このアプリで取り扱える形式。</returns>
    /// <exception cref="NotSupportedException">符号化、サンプルレート、チャンネル数のいずれかが対応範囲外の場合。</exception>
    public static AudioFormat Parse(string encoding, int rate, int channels)
    {
        var codec = encoding.ToLowerInvariant() switch
        {
            "audio/x-mulaw" or "audio/pcmu" => Codec.Pcmu,
            "audio/x-alaw" or "audio/pcma" => Codec.Pcma,
            "audio/pcm" or "audio/l16" => Codec.Pcm16,
            _ => throw new NotSupportedException("Unsupported audio encoding."),
        };
        if (rate is < 8000 or > 48000 || channels is < 1 or > 2)
        {
            throw new NotSupportedException("Unsupported audio rate or channel count.");
        }

        return new(codec, rate, channels);
    }
}
