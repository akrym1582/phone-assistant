using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>
/// Twilio へ送った AI 音声のうち、実際の再生確認を待っている区間を追います。割り込みによるクリアでも同名の通知が戻るため、クリア前の目印とは区別します。
/// </summary>
public sealed class PlaybackMarks
{
    private readonly Dictionary<string, AudioFrame> pending = new();

    /// <summary>
    /// Gets a value indicating whether any audio is awaiting playback confirmation.
    /// </summary>
    /// <remarks>
    /// 再生確認待ちの区間が一つ以上あるかどうかを取得します。割り込み時にクリアを送るか判断するための情報です。
    /// </remarks>
    public bool IsPlaying => pending.Count > 0;

    /// <summary>
    /// 音声を送信し、その再生確認を後から照合できるよう登録します。
    /// </summary>
    /// <param name="id">Twilio へ送るマーク名。</param>
    /// <param name="frame">このマークに対応する AI 音声フレーム。</param>
    public void Add(string id, AudioFrame frame) => pending.Add(id, frame);

    /// <summary>
    /// 通常の再生確認を録音履歴へ反映できる形にします。すでに割り込みで取り消されたマークは、再生済みに変更しません。
    /// </summary>
    /// <param name="id">Twilio から戻ったマーク名。</param>
    /// <returns>再生が確認されたフレーム。照合対象がなければ空です。</returns>
    public AudioFrame? Acknowledge(string id) => pending.Remove(id, out var frame) ? frame with { State = "played" } : null;

    /// <summary>
    /// 未確認の区間を割り込みで終了し、確認通知が遅れて届いても再生済みにならないよう記録します。
    /// </summary>
    /// <returns>割り込み時点で再生を確認できなかったフレーム。</returns>
    public AudioFrame[] Clear()
    {
        var frames = pending.Values.Select(frame => frame with { State = "cleared" }).ToArray();
        pending.Clear();
        return frames;
    }
}
