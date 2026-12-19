using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Concentus;
using Concentus.Enums;

namespace PhoneAssistant.Services;

/// <summary>区間の再生時間を保ったまま、最大 1 秒ずつ Ogg Opus に変換します。</summary>
internal static class RecordingDownload
{
    private const int Packet = 80;
    private const int Frames = 50;

    /// <summary>アプリが生成したステレオ PCM16 の WAV を読み、遅延と末尾の余白を除いた時間を記録します。</summary>
    /// <param name="wav">旧録音は 8 kHz、新しい録音は 16 kHz の再生ストリーム。</param>
    /// <param name="output">認可済みの応答先。</param>
    /// <param name="ct">切断時に変換を停止する通知。</param>
    /// <returns>最終ページの送信までの処理。</returns>
    internal static async Task Write(Stream wav, Stream output, CancellationToken ct)
    {
        var header = new byte[44];
        await wav.ReadExactlyAsync(header, ct);
        var rate = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(24));
        if (rate is not (8000 or 16000) || wav.Length <= 44 || wav.Length % 4 != 0)
        {
            throw new InvalidDataException("録音の形式が不正です。");
        }

        // 発信者と応答者の音が混ざらないよう、左右を独立したモノラルとして符号化します。
        var mapping = new byte[2];
        using var encoder = OpusCodecFactory.CreateMultiStreamEncoder(rate, 2, 255, out var streams, out var coupled, mapping, OpusApplication.OPUS_APPLICATION_AUDIO);
        encoder.Bitrate = 32000;
        encoder.UseVBR = false;
        var scale = 48000 / rate;
        var skip = encoder.Lookahead * scale;
        var end = skip + (((wav.Length - 44) / 4) * scale);
        var serial = Random.Shared.Next();
        var sequence = 0;
        var page = new byte[27 + Frames + (Packet * Frames)];
        var head = new byte[23];
        "OpusHead"u8.CopyTo(head);
        head[8] = 1;
        head[9] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), (ushort)skip);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(12), rate);
        head[18] = 1;
        head[19] = (byte)streams;
        head[20] = (byte)coupled;
        mapping.CopyTo(head, 21);
        head.CopyTo(page, 28);
        await Send(2, 0, 1, head.Length);
        "OpusTags"u8.CopyTo(page.AsSpan(28));
        page.AsSpan(36, 8).Clear();
        await Send(0, 0, 1, 16);

        var frame = new byte[rate / Frames * 4];
        long position = 0;
        while (position < end)
        {
            // Ogg Opus の時刻は入力の周波数によらず 48 kHz で数えます。
            var count = (int)Math.Min(Frames, (end - position + 959) / 960);
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var size = (int)Math.Min(frame.Length, wav.Length - wav.Position);
                await wav.ReadExactlyAsync(frame.AsMemory(0, size), ct);
                frame.AsSpan(size).Clear();
                var target = 27 + count + (i * Packet);
                if (encoder.EncodeMultistream(MemoryMarshal.Cast<byte, short>(frame), rate / Frames, page.AsSpan(target, Packet), Packet) != Packet)
                {
                    throw new InvalidDataException("録音を Opus に変換できません。");
                }
            }

            position += count * 960;
            await Send(position >= end ? (byte)4 : (byte)0, Math.Min(position, end), count, Packet);
        }

        ValueTask Send(byte flags, long time, int count, int size)
        {
            // 固定長の各パケットは 255 バイト未満なので長さを 1 バイトで表せます。
            "OggS"u8.CopyTo(page);
            page[5] = flags;
            BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(6), time);
            BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(14), serial);
            BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(18), sequence++);
            page.AsSpan(22, 4).Clear();
            page[26] = (byte)count;
            page.AsSpan(27, count).Fill((byte)size);
            var length = 27 + count + (count * size);
            uint crc = 0;
            foreach (var value in page.AsSpan(0, length))
            {
                crc ^= (uint)value << 24;
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc << 1) ^ ((crc & 0x80000000) == 0 ? 0u : 0x04c11db7u);
                }
            }

            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), crc);
            return output.WriteAsync(page.AsMemory(0, length), ct);
        }
    }
}
