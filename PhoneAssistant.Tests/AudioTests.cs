using System.Buffers.Binary;
using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

public sealed class AudioTests
{
    [Theory]
    [InlineData("AQIDBAUGBwg=")]
    [InlineData("/////////w==")]
    public void MatchingFormatsPreserveBase64AndSamples(string payload)
    {
        var route = new AudioRoute(AudioFormat.Twilio, AudioFormat.Parse("audio/pcmu", 8000, 1));
        var bytes = Convert.FromBase64String(payload);
        Assert.Same(payload, route.Relay(payload));
        Assert.Same(bytes, route.Transform(bytes));
    }

    [Theory]
    [InlineData("audio/opus", 8000, 1)]
    [InlineData("audio/pcmu", 0, 1)]
    [InlineData("audio/pcma", 8000, 3)]
    public void UnsupportedFormatsFailOnConnection(string codec, int rate, int channels) =>
        Assert.Throws<NotSupportedException>(() => AudioFormat.Parse(codec, rate, channels));

    [Theory]
    [InlineData(Codec.Pcmu, 0, 4)]
    [InlineData(Codec.Pcma, 0, 8)]
    [InlineData(Codec.Pcmu, 1075, 45)]
    [InlineData(Codec.Pcma, -1075, 45)]
    [InlineData(Codec.Pcma, -32000, 600)]
    [InlineData(Codec.Pcm16, 12000, 0)]
    public void TranscodingUsesExpectedSampleValues(Codec codec, short value, int tolerance)
    {
        var bytes = new byte[2];
        AudioCodec.Encode(bytes, codec, value);
        Assert.InRange(Math.Abs(AudioCodec.Decode(bytes, codec) - value), 0, tolerance);
    }

    [Theory]
    [InlineData(8000, 16000, 1, 2, 320)]
    [InlineData(16000, 8000, 2, 1, 80)]
    [InlineData(11025, 8000, 1, 1, 117)]
    public void ResamplingKeepsContinuityAcrossChunks(int from, int to, int inputChannels, int outputChannels, int frames)
    {
        var source = new AudioFormat(Codec.Pcm16, from, inputChannels);
        var target = new AudioFormat(Codec.Pcm16, to, outputChannels);
        var bytes = Enumerable.Repeat((byte)0x10, 160 * inputChannels * 2).ToArray();
        var split = new AudioRoute(source, target);
        var atOnce = new AudioRoute(source, target).Transform(bytes);
        Assert.Equal(frames * outputChannels * 2, atOnce.Length);
        var mid = bytes.Length / 2;
        Assert.Equal(atOnce, split.Transform(bytes[..mid]).Concat(split.Transform(bytes[mid..])).ToArray());
    }

    [Theory]
    [InlineData(20)]
    [InlineData(40)]
    [InlineData(80)]
    public void MissingFramesUsePcmuSilenceAndDecuplicate(long timestamp)
    {
        var buffer = new FrameBuffer();
        buffer.Add(timestamp, "AA==");
        buffer.Add(timestamp, "BA==");
        for (var i = 0; i < timestamp / 20; i++)
        {
            var gap = buffer.Take();
            Assert.True(gap.Missing);
            Assert.All(Convert.FromBase64String(gap.Payload), value => Assert.Equal(255, value));
        }

        var frame = buffer.Take();
        Assert.False(frame.Missing);
        Assert.Equal("AA==", frame.Payload);
        buffer.Add(timestamp, "Bw==");
        Assert.True(buffer.Take().Missing);
    }

    [Theory]
    [InlineData(true, "cleared")]
    [InlineData(false, "played")]
    public void AcknowledgementsAfterClearAreNotPlayed(bool clear, string result)
    {
        var marks = new PlaybackMarks();
        marks.Add("old", new(1, DateTimeOffset.UnixEpoch, [1], "sent"));
        Assert.True(marks.IsPlaying);
        Assert.Equal(result, (clear ? marks.Clear().Single() : marks.Acknowledge("old"))?.State);
        marks.Add("new", new(2, DateTimeOffset.UnixEpoch, [2], "sent"));
        Assert.Null(marks.Acknowledge("old"));
        Assert.Equal("played", marks.Acknowledge("new")?.State);
        Assert.False(marks.IsPlaying);
    }

    [Fact]
    public void PlaybackHasTwoTracksAtEightKilohertz()
    {
        var start = DateTimeOffset.UnixEpoch;
        var wave = RecordingRecovery.Wave(start, [new(0, start, [0], "received")], [new(1, start.AddMilliseconds(1), [0x80], "sent")]);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wave[..4]));
        Assert.Equal(2, BinaryPrimitives.ReadInt16LittleEndian(wave.AsSpan(22)));
        Assert.Equal(8000, BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(24)));
        Assert.True(BinaryPrimitives.ReadInt16LittleEndian(wave.AsSpan(44)) < 0);
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(wave.AsSpan(46)));
        Assert.True(BinaryPrimitives.ReadInt16LittleEndian(wave.AsSpan(78)) > 0);
    }
}
