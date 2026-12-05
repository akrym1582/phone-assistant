namespace PhoneAssistant.Models;

/// <summary>
/// 録音区間を復元するときの最小単位です。音声がなかった区間にも時刻と状態を残すと、後ろの発話が時系列からずれません。
/// </summary>
/// <param name="Index">重複や再生確認を照合できる、トラック内の連番。</param>
/// <param name="At">録音区間における先頭サンプルの時刻。</param>
/// <param name="Bytes">再生用の音声データ。状態だけを記録する場合は空です。</param>
/// <param name="State">受信、欠落、送信済み、再生済みなどの区別。</param>
public sealed record AudioFrame(long Index, DateTimeOffset At, byte[] Bytes, string State);
