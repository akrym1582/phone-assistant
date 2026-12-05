using System.Buffers.Binary;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>
/// 電話の音声形式を扱う処理の回帰テストです。発信者の音声が壊れたり、割り込み時に再生していない音声が履歴へ混ざったりするのを防ぎます。
/// </summary>
public sealed class AudioTests
{
    /// <summary>
    /// 入力と出力が同じ形式のとき、余計な再符号化でペイロードやバイト列が変わらないことを確認します。
    /// </summary>
    /// <param name="payload">元の 8 kHz μ-law を表す Base64。</param>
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

    /// <summary>
    /// 処理できない音声形式を中継開始時に検出し、不正な音声が後段へ流れないことを確認します。
    /// </summary>
    /// <param name="codec">接続先が通知した符号化の名前。</param>
    /// <param name="rate">接続先が通知したサンプルレート。</param>
    /// <param name="channels">接続先が通知したチャンネル数。</param>
    [Theory]
    [InlineData("audio/opus", 8000, 1)]
    [InlineData("audio/pcmu", 0, 1)]
    [InlineData("audio/pcma", 8000, 3)]
    public void UnsupportedFormatsFailOnConnection(string codec, int rate, int channels) =>
        Assert.Throws<NotSupportedException>(() => AudioFormat.Parse(codec, rate, channels));

    /// <summary>
    /// 各方式で振幅が維持されることを確認します。圧縮時の丸めと、極性やスケールが壊れる誤差を区別します。
    /// </summary>
    /// <param name="codec">試す符号化方式。</param>
    /// <param name="value">往復変換する線形振幅。</param>
    /// <param name="tolerance">量子化を考慮した許容誤差。</param>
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

    /// <summary>
    /// 同じ音声を一度に変換した結果と、分割して変換した結果を照合します。分割境界でサンプルが増減すると、長い通話で時刻がずれます。
    /// </summary>
    /// <param name="from">入力のサンプルレート。</param>
    /// <param name="to">出力のサンプルレート。</param>
    /// <param name="inputChannels">入力のチャンネル数。</param>
    /// <param name="outputChannels">出力のチャンネル数。</param>
    /// <param name="frames">期待する出力フレーム数。</param>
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

    /// <summary>
    /// フレームが遅れた時間でも時計が進み、届かなかった部分を無音と欠落として区別できることを確認します。
    /// </summary>
    /// <param name="timestamp">接続開始から、最初の音声が届くまでのミリ秒。</param>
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

    /// <summary>
    /// 再生確認前に割り込んだ場合、Twilio から同じマークが返っても再生済み扱いにならないことを確認します。
    /// </summary>
    /// <param name="clear">再生確認の前にクリアするかどうか。</param>
    /// <param name="result">最後に残るべきフレームの状態。</param>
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

    /// <summary>
    /// 発信者と AI が左右に割り当てられ、途中の無音を飛ばさずブラウザーで再生できる WAV になっていることを確認します。
    /// </summary>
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
