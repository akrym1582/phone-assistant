using System.Buffers.Binary;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

public enum Codec
{
    Pcmu,
    Pcma,
    Pcm16,
}

public sealed record AudioFormat(Codec Codec, int Rate, int Channels)
{
    public static AudioFormat Twilio { get; } = new(Codec.Pcmu, 8000, 1);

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

    public int SampleBytes => Codec == Codec.Pcm16 ? 2 : 1;
}

public sealed class AudioRoute(AudioFormat source, AudioFormat target)
{
    private long inputFrames;
    private long outputFrames;

    public string Relay(string base64) => source == target ? base64 : Convert.ToBase64String(Transform(Convert.FromBase64String(base64)));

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

public static class AudioCodec
{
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

public sealed class PlaybackMarks
{
    private readonly Dictionary<string, AudioFrame> pending = new();

    public bool IsPlaying => pending.Count > 0;

    public void Add(string id, AudioFrame frame) => pending.Add(id, frame);

    public AudioFrame? Acknowledge(string id) => pending.Remove(id, out var frame) ? frame with { State = "played" } : null;

    public AudioFrame[] Clear()
    {
        var frames = pending.Values.Select(frame => frame with { State = "cleared" }).ToArray();
        pending.Clear();
        return frames;
    }
}

public sealed class FrameBuffer
{
    private readonly SortedDictionary<long, string> frames = new();
    private long next;
    public static byte[] Silence { get; } = Enumerable.Repeat((byte)0xFF, 160).ToArray();

    public bool HasPending => frames.Count > 0;

    public void Add(long timestamp, string base64)
    {
        var index = timestamp / 20;
        if (index >= next && index < next + 500)
        {
            frames.TryAdd(index, base64);
        }
    }

    public (long Index, string Payload, bool Missing) Take()
    {
        var index = next++;
        return frames.Remove(index, out var base64)
            ? (index, base64, false) : (index, Convert.ToBase64String(Silence), true);
    }
}
