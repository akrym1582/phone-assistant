using System.Runtime.InteropServices;

namespace PhoneAssistant.Services;

/// <summary>SDL2 の既定の録音・再生デバイスを会話中だけ開きます。</summary>
internal sealed class ConsoleAudio : IDisposable
{
    private const string Library = "SDL2";
    private const uint Audio = 0x10;
    private readonly uint microphone;
    private readonly uint speaker;

    static ConsoleAudio()
    {
        if (OperatingSystem.IsLinux())
        {
            NativeLibrary.SetDllImportResolver(typeof(ConsoleAudio).Assembly, (name, assembly, path) =>
                name == Library ? NativeLibrary.Load("libSDL2-2.0.so.0", assembly, path) : IntPtr.Zero);
        }
    }

    /// <summary>Initializes a new instance of the <see cref="ConsoleAudio"/> class.</summary>
    /// <remarks>16 kHz モノラルのリトルエンディアン PCM で入出力を開始します。</remarks>
    internal ConsoleAudio()
    {
        if (Init(Audio) != 0)
        {
            throw Failure();
        }

        try
        {
            var spec = new AudioSpec(16000, 0x8010, 1, 0, 256, 0, 0, IntPtr.Zero, IntPtr.Zero);
            speaker = Open(IntPtr.Zero, 0, ref spec, IntPtr.Zero, 0);
            if (speaker == 0)
            {
                throw Failure();
            }

            microphone = Open(IntPtr.Zero, 1, ref spec, IntPtr.Zero, 0);
            if (microphone == 0)
            {
                throw Failure();
            }

            Pause(speaker, 0);
            Pause(microphone, 0);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (microphone != 0)
        {
            Close(microphone);
        }

        if (speaker != 0)
        {
            Close(speaker);
        }

        Quit(Audio);
    }

    /// <summary>マイクに一つのフレームがそろったら読み取ります。</summary>
    /// <param name="frame">20 ミリ秒分の保存先。</param>
    /// <returns>全サンプルを取得できた場合は真。</returns>
    internal bool Read(byte[] frame) => Size(microphone) >= frame.Length && Dequeue(microphone, frame, (uint)frame.Length) == frame.Length;

    /// <summary>AI の応答をスピーカーの再生キューに追加します。</summary>
    /// <param name="data">形式変換済みの音声。</param>
    internal void Play(byte[] data)
    {
        if (Queue(speaker, data, (uint)data.Length) != 0)
        {
            throw Failure();
        }
    }

    private static InvalidOperationException Failure() => new(Marshal.PtrToStringUTF8(Error()));

    [DllImport(Library, EntryPoint = "SDL_InitSubSystem", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Init(uint flags);

    [DllImport(Library, EntryPoint = "SDL_QuitSubSystem", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Quit(uint flags);

    [DllImport(Library, EntryPoint = "SDL_OpenAudioDevice", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint Open(IntPtr device, int capture, ref AudioSpec spec, IntPtr obtained, int changes);

    [DllImport(Library, EntryPoint = "SDL_CloseAudioDevice", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Close(uint device);

    [DllImport(Library, EntryPoint = "SDL_PauseAudioDevice", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Pause(uint device, int pause);

    [DllImport(Library, EntryPoint = "SDL_GetQueuedAudioSize", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint Size(uint device);

    [DllImport(Library, EntryPoint = "SDL_DequeueAudio", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint Dequeue(uint device, [Out] byte[] data, uint length);

    [DllImport(Library, EntryPoint = "SDL_QueueAudio", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Queue(uint device, byte[] data, uint length);

    [DllImport(Library, EntryPoint = "SDL_GetError", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr Error();

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct AudioSpec(
        int Frequency, ushort Format, byte Channels, byte Silence, ushort Samples, ushort Padding,
        uint BufferSize, IntPtr Callback, IntPtr UserData);
}
