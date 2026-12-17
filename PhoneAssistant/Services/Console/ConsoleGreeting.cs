using System.Buffers.Binary;

namespace PhoneAssistant.Services;

/// <summary>会話テストの接続直後に環境音で挨拶が遮られるのを防ぎます。</summary>
/// <param name="greeting">直接接続で促す挨拶。Foundry のテンプレートを使う場合は空にします。</param>
/// <param name="language">模擬発信者の言語。</param>
internal sealed class ConsoleGreeting(string? greeting, string language = "ja-JP")
{
    private volatile bool speaking;
    private bool prompted;

    /// <summary>連続して届く無音を発話終了の判定から除きます。</summary>
    /// <param name="pcm">16 ビットの音声フレーム。</param>
    /// <returns>振幅がしきい値を超えた場合は真。</returns>
    internal static bool HasSpeech(ReadOnlySpan<byte> pcm)
    {
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            if (BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]) is > 128 or < -128)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>マイクが無音の時間を含めて会話開始を進め、待ち続けないようにします。</summary>
    /// <param name="elapsed">接続後に無音を送り始めてからの時間。</param>
    /// <returns>マイク入力をまだ保留する場合は真。</returns>
    internal bool Waiting(TimeSpan elapsed) => !speaking && elapsed < TimeSpan.FromSeconds(3);

    /// <summary>無音フレームと実際の発話を区別してマイクを有効にします。</summary>
    /// <param name="pcm">スピーカー用の 16 ビット PCM。文字起こしで発話を確認した場合は空にします。</param>
    internal void Observe(ReadOnlySpan<byte> pcm = default)
    {
        speaking |= pcm.IsEmpty || HasSpeech(pcm);
    }

    /// <summary>開始時の指示だけで挨拶した場合は追加の指示を送信しません。</summary>
    /// <param name="elapsed">無音送信を開始してからの時間。</param>
    /// <returns>Live API に一度だけ送る指示。不要なら空。</returns>
    internal object? Prompt(TimeSpan elapsed)
    {
        if (prompted || string.IsNullOrWhiteSpace(greeting) || elapsed < TimeSpan.FromSeconds(2) || !Waiting(elapsed))
        {
            return null;
        }

        prompted = true;
        return new
        {
            type = "session.instructions.append",
            delegation_id = (string?)null,
            content = $"電話がつながりました。まだ挨拶していなければ、相手の発話を待たずに今すぐ「{greeting}」を {language} で一度だけ話し、その後は相手の用件を聞いてください。",
        };
    }
}
