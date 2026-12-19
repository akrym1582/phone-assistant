using System.Buffers.Binary;
using Concentus;
using Concentus.Structs;

namespace PhoneAssistant.Services;

/// <summary>ブラウザー録音の独立した左右の Opus パケットを 16 kHz ステレオ PCM に復元します。</summary>
internal static class BrowserOpus
{
    /// <summary>旧 PCM のバイト数（最大 320000）と区別するため、サンプル数に加える値。</summary>
    internal const int Marker = 1 << 20;

    /// <summary>5 秒分に各チャンネルの遅延分を加えた最大サイズ。</summary>
    internal const int MaxBytes = 4 + (2 * 251 * PacketBytes);

    private const int PacketBytes = 40;
    private const int FrameSamples = 320;
    private const int Skip = 104;
    private const int Rate = 16000;

    /// <summary>長さとパケットの時間を照合してから、保存マーカー用のサンプル数を取得します。</summary>
    /// <param name="data">有効長と発信者・担当者の順で並ぶ固定長パケット。</param>
    /// <returns>片側の有効サンプル数。形式が不正な場合はゼロ。</returns>
    internal static int Samples(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 4 or > MaxBytes)
        {
            return 0;
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(data);
        if (count is < 1 or > Rate * 5)
        {
            return 0;
        }

        var frames = ((count + FrameSamples - 1) / FrameSamples) + 1;
        if (data.Length != 4 + (2 * frames * PacketBytes))
        {
            return 0;
        }

        for (var offset = 4; offset < data.Length; offset += PacketBytes)
        {
            var packet = data.Slice(offset, PacketBytes);
            if ((packet[0] & 4) != 0 || OpusPacketInfo.GetNumSamples(packet, Rate) != FrameSamples)
            {
                return 0;
            }
        }

        return count;
    }

    /// <summary>断片ごとにデコーダーを初期化し、遅延と端数の無音を取り除きます。</summary>
    /// <param name="data">保存済みの録音断片。</param>
    /// <param name="count">通話履歴に記録した片側のサンプル数。</param>
    /// <returns>左が発信者で右が担当者の PCM16。破損時は欠落として扱うため空を返します。</returns>
    internal static byte[]? Decode(ReadOnlySpan<byte> data, int count)
    {
        if (count <= 0 || Samples(data) != count)
        {
            return null;
        }

        var result = new byte[count * 4];
        var length = (data.Length - 4) / 2;
        Span<short> frame = stackalloc short[FrameSamples];
        try
        {
            for (var channel = 0; channel < 2; channel++)
            {
                using var decoder = OpusCodecFactory.CreateDecoder(Rate, 1);
                var packets = data.Slice(4 + (channel * length), length);
                var sample = -Skip;
                for (var offset = 0; offset < length; offset += PacketBytes)
                {
                    if (decoder.Decode(packets.Slice(offset, PacketBytes), frame, FrameSamples, false) != FrameSamples)
                    {
                        return null;
                    }

                    foreach (var value in frame)
                    {
                        if (sample >= 0 && sample < count)
                        {
                            BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan((sample * 4) + (channel * 2)), value);
                        }

                        sample++;
                    }
                }
            }
        }
        catch (Exception error) when (error is OpusException or ArgumentException or InvalidDataException)
        {
            return null;
        }

        return result;
    }
}
