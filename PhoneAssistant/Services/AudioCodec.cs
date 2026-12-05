using System.Buffers.Binary;

namespace PhoneAssistant.Services;

/// <summary>
/// 電話用の圧縮サンプルと、計算しやすい線形 PCM を相互に扱います。音量判定と WAV 復元が同じサンプル解釈を使うための境界です。
/// </summary>
public static class AudioCodec
{
    /// <summary>
    /// 受け取った先頭サンプルを振幅として比較できる線形値へ戻します。
    /// </summary>
    /// <param name="data">符号化された先頭 1 サンプルを含む領域。</param>
    /// <param name="codec">入力に使われた符号化方式。</param>
    /// <returns>符号付き 16 ビットの線形振幅。</returns>
    public static short Decode(ReadOnlySpan<byte> data, Codec codec)
    {
        if (codec == Codec.Pcm16)
        {
            return BinaryPrimitives.ReadInt16LittleEndian(data);
        }

        if (codec == Codec.Pcmu)
        {
            var code = (~data[0]) & 255;
            var magnitude = (((code & 15) << 3) + 132) << ((code >> 4) & 7);
            return (short)((code & 128) != 0 ? 132 - magnitude : magnitude - 132);
        }

        var a = data[0] ^ 0x55;
        var segment = (a >> 4) & 7;
        var value = (a & 15) << 4;
        value = segment switch { 0 => value + 8, 1 => value + 264, _ => (value + 264) << (segment - 1) };
        return (short)((a & 128) == 0 ? -value : value);
    }

    /// <summary>
    /// 線形の振幅を、中継先が期待する 1 サンプル分のバイト表現に書き込みます。圧縮形式では近い値に丸められます。
    /// </summary>
    /// <param name="data">方式ごとに十分な幅を持つ書き込み先。</param>
    /// <param name="codec">書き込みに使う符号化方式。</param>
    /// <param name="sample">変換したい線形振幅。</param>
    public static void Encode(Span<byte> data, Codec codec, short sample)
    {
        if (codec == Codec.Pcm16)
        {
            BinaryPrimitives.WriteInt16LittleEndian(data, sample);
            return;
        }

        var magnitude = Math.Abs((int)sample);
        if (codec == Codec.Pcmu)
        {
            magnitude = Math.Min(32635, magnitude) + 132;
            var exponent = System.Numerics.BitOperations.Log2((uint)magnitude) - 7;
            data[0] = (byte)~((sample < 0 ? 128 : 0) | (exponent << 4) | ((magnitude >> (exponent + 3)) & 15));
            return;
        }

        magnitude = Math.Min(32767, sample < 0 ? magnitude - 1 : magnitude);
        var segment = Math.Max(0, System.Numerics.BitOperations.Log2((uint)(magnitude | 0xFF)) - 7);
        data[0] = (byte)(((sample >= 0 ? 128 : 0) | (segment << 4) | ((magnitude >> Math.Max(4, segment + 3)) & 15)) ^ 0x55);
    }
}
