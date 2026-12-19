using System.Buffers.Binary;
using Concentus;
using Concentus.Enums;
using Concentus.Structs;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>AI と担当者の録音を左右独立の Opus で管理します。</summary>
internal static class RecordingOpus
{
    /// <summary>旧 PCM のバイト数（最大 320000）と区別するため、サンプル数に加える値。</summary>
    internal const int Marker = 1 << 20;

    /// <summary>5 秒分に各チャンネルの遅延分を加えた最大サイズ。</summary>
    internal const int MaxBytes = 4 + (2 * 251 * PacketBytes);

    private const int PacketBytes = 40;
    private const int FrameSamples = 320;
    private const int Skip = 104;
    private const int Rate = 16000;

    /// <summary>左右の 8 kHz μ-law を各 16 kbps の独立パケットに変換します。</summary>
    /// <param name="left">発信者の音声。</param>
    /// <param name="right">AI の送信音声。</param>
    /// <returns>16 kHz 換算の有効長と左右の固定長パケット。</returns>
    internal static byte[] Encode(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        const int samples = FrameSamples / 2;
        var count = Math.Max(left.Length, right.Length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 40000);
        var frames = ((count + samples - 1) / samples) + 1;
        var result = new byte[4 + (frames * PacketBytes * 2)];
        BinaryPrimitives.WriteInt32LittleEndian(result, count * 2);
        Span<short> frame = stackalloc short[samples];
        for (var channel = 0; channel < 2; channel++)
        {
            var source = channel == 0 ? left : right;
            using var encoder = OpusCodecFactory.CreateEncoder(8000, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
            encoder.Bitrate = 16000;
            encoder.UseVBR = false;
            for (var i = 0; i < frames; i++)
            {
                frame.Clear();
                var start = i * samples;
                for (var j = 0; j < samples && start + j < source.Length; j++)
                {
                    frame[j] = AudioCodec.Decode(source.Slice(start + j, 1), Codec.Pcmu);
                }

                var offset = 4 + (((channel * frames) + i) * PacketBytes);
                if (encoder.Encode(frame, samples, result.AsSpan(offset, PacketBytes), PacketBytes) != PacketBytes)
                {
                    throw new InvalidDataException("Opus の固定長圧縮に失敗しました。");
                }
            }
        }

        return result;
    }

    /// <summary>両回線の録音断片を同じ拡張子で保存します。</summary>
    /// <param name="audio">非公開ストア。</param>
    /// <param name="key">拡張子を除く断片キー。</param>
    /// <param name="data">左右の圧縮データ。</param>
    /// <param name="ct">保存中止の通知。</param>
    /// <returns>書き込み完了。</returns>
    internal static Task Save(IAudioStore audio, string key, byte[] data, CancellationToken ct) =>
        audio.Put(key + ".opusbin", data, ct);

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
