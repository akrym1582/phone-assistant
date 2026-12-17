using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>
/// 管理設定を公開する際、音声エージェント側にも対応する版を作るための境界です。
/// </summary>
public interface IAgentPublisher
{
    /// <summary>接続方式が変わった場合は公開済みの版を作り直します。</summary>
    /// <param name="version">前回の公開先が返した版番号。</param>
    /// <returns>同じ内容であれば版番号を引き継げるかどうか。</returns>
    bool CanReuse(string version) => version.Length > 0;

    /// <summary>
    /// 電話応対に必要な方針を公開先へ登録し、以後の通話で同じ設定を指定できる識別子を得ます。
    /// </summary>
    /// <param name="prompts">検証済みの案内文と応対方針。</param>
    /// <param name="ct">公開先との通信を中止するためのトークン。</param>
    /// <returns>後続の通話で接続先を固定する版番号。</returns>
    Task<string> Publish(Prompts prompts, CancellationToken ct);
}
