using NAudio.Wave;

namespace PhoneAssistant.Services;

/// <summary>Windows の既定の録音・再生デバイスを NAudio 経由で使用します。</summary>
internal sealed class WindowsConsoleAudio : IConsoleAudio
{
    private readonly IWaveIn microphone;
    private readonly IWavePlayer speaker;
    private readonly BufferedWaveProvider input;
    private readonly BufferedWaveProvider output;
    private volatile Exception? failure;
    private bool disposed;

    /// <summary>Initializes a new instance of the <see cref="WindowsConsoleAudio"/> class.</summary>
    /// <remarks>デバイス番号 -1 で Windows の既定デバイスを選びます。</remarks>
    internal WindowsConsoleAudio()
        : this(new WaveInEvent { DeviceNumber = -1, BufferMilliseconds = 20 }, new WaveOutEvent { DeviceNumber = -1, DesiredLatency = 100 })
    {
    }

    /// <summary>Initializes a new instance of the <see cref="WindowsConsoleAudio"/> class.</summary>
    /// <param name="microphone">会話終了時に解放する録音元。</param>
    /// <param name="speaker">会話終了時に解放する再生先。</param>
    internal WindowsConsoleAudio(IWaveIn microphone, IWavePlayer speaker)
    {
        this.microphone = microphone;
        this.speaker = speaker;
        var format = new WaveFormat(16000, 16, 1);
        input = new BufferedWaveProvider(format) { ReadFully = false, DiscardOnBufferOverflow = true };
        output = new BufferedWaveProvider(format) { BufferDuration = TimeSpan.FromSeconds(30) };
        try
        {
            microphone.WaveFormat = format;
            microphone.DataAvailable += Capture;
            microphone.RecordingStopped += Stopped;
            speaker.PlaybackStopped += Stopped;
            speaker.Init(output);
            speaker.Play();
            microphone.StartRecording();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    public bool Read(byte[] frame)
    {
        if (failure is { } error)
        {
            throw new InvalidOperationException($"音声デバイスが停止しました。{error.Message}", error);
        }

        return input.BufferedBytes >= frame.Length && input.Read(frame, 0, frame.Length) == frame.Length;
    }

    /// <inheritdoc/>
    public void Play(byte[] data) => output.AddSamples(data, 0, data.Length);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        microphone.DataAvailable -= Capture;
        microphone.RecordingStopped -= Stopped;
        speaker.PlaybackStopped -= Stopped;
        try
        {
            microphone.Dispose();
        }
        finally
        {
            speaker.Dispose();
        }
    }

    private void Capture(object? sender, WaveInEventArgs args) => input.AddSamples(args.Buffer, 0, args.BytesRecorded);

    private void Stopped(object? sender, StoppedEventArgs args) =>
        failure = args.Exception ?? new InvalidOperationException("マイクとスピーカーの接続を確認してください。");
}
