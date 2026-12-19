namespace PhoneAssistant.Models;

/// <summary>
/// 一つの連続した接続として追跡する音声区間です。再接続すると同じ通話内でも新しい区間になります。
/// </summary>
/// <param name="Id">履歴や再生ファイルを区間と結びつける識別子。</param>
/// <param name="Started">接続が始まった時刻。</param>
/// <param name="Ended">接続が終了した時刻。未確定なら空です。</param>
/// <param name="Available">この区間の再生ファイルを管理画面から取得できるかどうか。</param>
/// <param name="PlaybackRevision">公開した WAV の識別子。従来のファイル名を使う録音では省略します。</param>
/// <param name="OperatorAudio">担当者との会話を含む区間なら真。</param>
/// <param name="TranscriptionStatus">担当者区間の文字起こしの状態。空なら未処理、missing は Speech 未設定による記録欠落です。</param>
public sealed record AudioSegment(
    string Id,
    DateTimeOffset Started,
    DateTimeOffset? Ended = null,
    bool Available = false,
    string? PlaybackRevision = null,
    bool OperatorAudio = false,
    string? TranscriptionStatus = null)
{
    /// <summary>
    /// 履歴が指す再生ファイルのキーを取得します。復元処理が重なっても、別の処理が確定済みのファイルを上書きしません。
    /// </summary>
    /// <param name="callId">この区間を含む元の着信の CallSid。</param>
    /// <returns>録音ストア内で再生ファイルを特定するキー。</returns>
    public string PlaybackKey(string callId) => PlaybackRevision is null
        ? $"{callId}/{Id}/playback.wav"
        : $"{callId}/{Id}/playback-{PlaybackRevision}.wav";
}
