namespace PhoneAssistant.Models;

/// <summary>
/// 複数の音声フレームをまとめて保存する単位です。再接続後の音声やもう一方の話者の音声と混ざらないよう区別します。
/// </summary>
/// <param name="Segment">元の録音区間の識別子。</param>
/// <param name="Track">発信者、AI の送信音声、または AI の再生確認。</param>
/// <param name="Sequence">トラックごとにチャンクを順序付ける番号。</param>
/// <param name="Frames">このチャンクに保存したフレーム。</param>
public sealed record AudioChunk(string Segment, string Track, int Sequence, AudioFrame[] Frames);
