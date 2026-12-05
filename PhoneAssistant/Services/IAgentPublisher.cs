using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>
/// 管理設定を公開する際、音声エージェント側にも対応する版を作るための境界です。
/// </summary>
public interface IAgentPublisher
{
    /// <summary>
    /// 電話応対に必要な方針を公開先へ登録し、以後の通話で同じ設定を指定できる識別子を得ます。
    /// </summary>
    /// <param name="prompts">検証済みの案内文と応対方針。</param>
    /// <param name="ct">公開先との通信を中止するためのトークン。</param>
    /// <returns>後続の通話で接続先を固定する版番号。</returns>
    Task<string> Publish(Prompts prompts, CancellationToken ct);
}
