namespace PhoneAssistant.Services;

/// <summary>
/// Twilio から届くフレームを 20 ミリ秒単位の発話時刻にそろえます。通信の揺れで欠けても、後ろのフレームを前に詰めないために使います。
/// </summary>
public sealed class FrameBuffer
{
    private readonly SortedDictionary<long, string> frames = new();
    private long next;

    /// <summary>
    /// Gets one 20 millisecond frame of mu-law silence.
    /// </summary>
    /// <remarks>
    /// 8 kHz の μ-law で 20 ミリ秒に相当する無音を取得します。呼び出し元は共有バイト列を書き換えないでください。
    /// </remarks>
    public static byte[] Silence { get; } = Enumerable.Repeat((byte)0xFF, 160).ToArray();

    /// <summary>
    /// Gets a value indicating whether unconsumed input frames remain.
    /// </summary>
    /// <remarks>
    /// まだ取り出していない音声が残っているかどうかを取得します。切断時に保存できる残りの範囲を判定できます。
    /// </remarks>
    public bool HasPending => frames.Count > 0;

    /// <summary>
    /// 未処理の時間枠に音声を預けます。遅れて届いた重複が、すでに保存した録音を置き換えないようにします。
    /// </summary>
    /// <param name="timestamp">Twilio の接続開始からのミリ秒。</param>
    /// <param name="base64">その時刻の音声ペイロード。</param>
    public void Add(long timestamp, string base64)
    {
        var index = timestamp / 20;
        if (index >= next && index < next + 500)
        {
            frames.TryAdd(index, base64);
        }
    }

    /// <summary>
    /// 次の時間枠を進めます。音声が来ていなければ無音を渡し、録音では欠落として区別できる印を残します。
    /// </summary>
    /// <returns>時間枠の連番、音声ペイロード、欠落を示すフラグ。</returns>
    public (long Index, string Payload, bool Missing) Take()
    {
        var index = next++;
        return frames.Remove(index, out var base64)
            ? (index, base64, false) : (index, Convert.ToBase64String(Silence), true);
    }
}
