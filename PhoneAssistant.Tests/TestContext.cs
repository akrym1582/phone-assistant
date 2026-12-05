namespace PhoneAssistant.Tests;

/// <summary>
/// ホストの要求には結びつかない単体テストで、ストレージや通話サービスを呼ぶための共通設定です。
/// </summary>
internal static class TestContext
{
    /// <summary>
    /// Gets the cancellation token for operations that should run to completion.
    /// </summary>
    /// <remarks>
    /// 検証側から途中でキャンセルしない操作用のトークンを取得します。待ち時間を試すテストでは個別の期限を使います。
    /// </remarks>
    public static CancellationToken Token => CancellationToken.None;
}
