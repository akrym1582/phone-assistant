using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>期限切れの音声接続を照合するための回線ごとの契約です。</summary>
internal interface IRecoveryProvider
{
    /// <summary>Gets a value indicating whether the line is configured. 自動再接続を停止中も終話確認は継続します。</summary>
    bool Configured { get; }

    /// <summary>回線からの通知または定期監視の時刻を待ちます。</summary>
    /// <param name="ct">監視の停止。</param>
    /// <returns>次の照合を行う場合は真。</returns>
    ValueTask<bool> Wait(CancellationToken ct);

    /// <summary>期限を迎えた接続を列挙します。</summary>
    /// <param name="ct">監視の停止。</param>
    /// <returns>回線別の制御文書。</returns>
    IAsyncEnumerable<MediaLease> Due(CancellationToken ct);

    /// <summary>担当権を再確認し、回線の状態に応じて復旧または終話を進めます。</summary>
    /// <param name="lease">検索時点の制御文書。</param>
    /// <param name="ct">監視の停止。</param>
    /// <returns>対象の照合を待つタスク。</returns>
    Task Process(MediaLease lease, CancellationToken ct);
}
