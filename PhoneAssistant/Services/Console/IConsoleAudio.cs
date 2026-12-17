namespace PhoneAssistant.Services;

/// <summary>会話テスト中だけ利用する既定のマイクとスピーカーです。</summary>
internal interface IConsoleAudio : IDisposable
{
    /// <summary>マイクの入力が 1 フレームに満たない場合は次の読み取りまで保持します。</summary>
    /// <param name="frame">20 ミリ秒のモノラル PCM を受け取る領域。</param>
    /// <returns>フレームを取得できた場合は真。</returns>
    bool Read(byte[] frame);

    /// <summary>変換済みの AI 音声を再生順に追加します。</summary>
    /// <param name="data">16 kHz、16 ビットのモノラル PCM。</param>
    void Play(byte[] data);
}
