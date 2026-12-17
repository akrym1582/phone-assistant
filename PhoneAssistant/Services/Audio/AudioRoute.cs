namespace PhoneAssistant.Services;

/// <summary>
/// 一方向の音声を相手が受け取れる形式にそろえます。連続するフレームを同じ経路に通すと、サンプルレート変換で端数が残っても時間のずれが積み重なりません。
/// </summary>
/// <param name="source">入力側が送る音声の形式。</param>
/// <param name="target">出力側が受け取る音声の形式。</param>
public sealed class AudioRoute(AudioFormat source, AudioFormat target)
{
    private long inputFrames;
    private long outputFrames;

    /// <summary>
    /// WebSocket の音声ペイロードを中継先へ渡せる形にします。同形式の経路では Base64 の文字列も維持します。
    /// </summary>
    /// <param name="base64">入力側から届いた Base64 エンコード済みの音声。</param>
    /// <returns>出力側へ送る Base64 ペイロード。</returns>
    public string Relay(string base64) => source == target ? base64 : Convert.ToBase64String(Transform(Convert.FromBase64String(base64)));

    /// <summary>
    /// デコード済みの音声を経路に沿って変換します。複数回の呼び出しで、同じストリームのサンプル位置を共有します。
    /// </summary>
    /// <param name="data">入力形式に合う連続した音声バイト列。</param>
    /// <returns>出力形式に変換されたバイト列。同形式なら入力を再利用します。</returns>
    /// <exception cref="InvalidDataException">末尾が不完全なサンプルで終わっている場合。</exception>
    public byte[] Transform(byte[] data)
    {
        if (source == target)
        {
            return data;
        }

        var stride = source.Channels * source.SampleBytes;
        if (data.Length % stride != 0)
        {
            throw new InvalidDataException("Incomplete PCM sample.");
        }

        var frames = data.Length / stride;
        var previous = inputFrames;
        inputFrames += frames;
        using var output = new MemoryStream();
        Span<byte> sample = stackalloc byte[2];
        while ((outputFrames * source.Rate) / target.Rate < inputFrames)
        {
            var index = checked((int)(((outputFrames * source.Rate) / target.Rate) - previous));
            var left = AudioCodec.Decode(data.AsSpan(index * stride), source.Codec);
            var right = source.Channels == 2 ? AudioCodec.Decode(data.AsSpan((index * stride) + source.SampleBytes), source.Codec) : left;
            AudioCodec.Encode(sample, target.Codec, target.Channels == 1 ? (short)((left + right) / 2) : left);
            output.Write(sample[..target.SampleBytes]);
            if (target.Channels == 2)
            {
                AudioCodec.Encode(sample, target.Codec, right);
                output.Write(sample[..target.SampleBytes]);
            }

            outputFrames++;
        }

        return output.ToArray();
    }
}
