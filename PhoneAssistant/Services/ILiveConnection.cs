namespace PhoneAssistant.Services;

/// <summary>
/// 音声エージェントに接続する境界です。通話処理を検証するときは、接続先をテスト用の WebSocket に差し替えられます。
/// </summary>
public interface ILiveConnection
{
    /// <summary>
    /// 指定した版の音声エージェントへ接続します。確定した音声形式は接続後の開始イベントから読み取ります。
    /// </summary>
    /// <param name="version">通話が参照している Foundry の公開版。</param>
    /// <param name="ct">接続待ちを中止するためのトークン。</param>
    /// <returns>音声イベントを送受信する JSON ソケット。</returns>
    Task<JsonSocket> Connect(string version, CancellationToken ct);
}
