using Moq;
using NAudio.Wave;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>Windows の音声機器を開かずに会話テスト用の録音と再生を検証します。</summary>
public sealed class WindowsConsoleAudioTests
{
    /// <summary>分割された録音を 20 ミリ秒分そろえて読み取り、再生側には連続した PCM を渡します。</summary>
    [Fact]
    public void Duplex()
    {
        var microphone = new Mock<IWaveIn>();
        var speaker = new Mock<IWavePlayer>();
        IWaveProvider? playback = null;
        speaker.Setup(device => device.Init(It.IsAny<IWaveProvider>())).Callback<IWaveProvider>(provider => playback = provider);
        using (var audio = new WindowsConsoleAudio(microphone.Object, speaker.Object))
        {
            Assert.NotNull(playback);
            Assert.Equal(16000, playback.WaveFormat.SampleRate);
            Assert.Equal(16, playback.WaveFormat.BitsPerSample);
            Assert.Equal(1, playback.WaveFormat.Channels);
            var frame = new byte[640];
            var samples = Enumerable.Repeat((byte)42, 640).ToArray();
            microphone.Raise(device => device.DataAvailable += null, new WaveInEventArgs(samples, 320));
            Assert.False(audio.Read(frame));
            microphone.Raise(device => device.DataAvailable += null, new WaveInEventArgs(samples, 320));
            Assert.True(audio.Read(frame));
            Assert.Equal(samples, frame);
            Assert.False(audio.Read(frame));

            audio.Play([1, 2]);
            audio.Play([3, 4]);
            var result = new byte[6];
            Assert.Equal(6, playback.Read(result, 0, result.Length));
            Assert.Equal(new byte[] { 1, 2, 3, 4, 0, 0 }, result);
            speaker.Raise(device => device.PlaybackStopped += null, new StoppedEventArgs(new IOException("停止")));
            Assert.Throws<InvalidOperationException>(() => audio.Read(frame));
        }

        microphone.Verify(device => device.Dispose(), Times.Once);
        speaker.Verify(device => device.Dispose(), Times.Once);
    }

    /// <summary>マイクを開始できないときは再生デバイスも解放して再試行できるようにします。</summary>
    [Fact]
    public void StartupFailure()
    {
        var microphone = new Mock<IWaveIn>();
        var speaker = new Mock<IWavePlayer>();
        microphone.Setup(device => device.StartRecording()).Throws<InvalidOperationException>();
        Assert.Throws<InvalidOperationException>(() => new WindowsConsoleAudio(microphone.Object, speaker.Object));
        microphone.Verify(device => device.Dispose(), Times.Once);
        speaker.Verify(device => device.Dispose(), Times.Once);
    }
}
