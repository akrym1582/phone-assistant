namespace PhoneAssistant.Services;

/// <summary>切断通知が届かないプロセス停止も、共有した所有期限から検出します。</summary>
/// <typeparam name="T">回線ごとに独立した監視を行うための実装型。</typeparam>
/// <param name="recovery">回線固有の待機と照合処理。</param>
/// <param name="log">障害時に再照合が必要な通話を記録します。</param>
internal sealed class MediaRecoveryWorker<T>(T recovery, ILogger<MediaRecoveryWorker<T>> log) : BackgroundService
    where T : IRecoveryProvider
{
    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (await recovery.Wait(stoppingToken))
        {
            if (!recovery.Configured)
            {
                continue;
            }

            try
            {
                await Parallel.ForEachAsync(
                    recovery.Due(stoppingToken),
                    new ParallelOptions { CancellationToken = stoppingToken, MaxDegreeOfParallelism = 8 },
                    async (lease, ct) =>
                    {
                        try
                        {
                            await recovery.Process(lease, ct);
                        }
                        catch (Exception e) when (!ct.IsCancellationRequested)
                        {
                            log.LogWarning("{Provider} recovery deferred {Call} {Error}", typeof(T).Name, lease.Id, e.GetType().Name);
                        }
                    });
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("{Provider} lease query failed {Error}", typeof(T).Name, e.GetType().Name);
            }
        }
    }
}
