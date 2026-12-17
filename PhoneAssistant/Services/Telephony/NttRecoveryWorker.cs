namespace PhoneAssistant.Services;

/// <summary>切断通知が届かないプロセス停止も、共有した所有期限から検出します。</summary>
internal sealed class NttRecoveryWorker(NttCpaas api, NttRecovery recovery, ILogger<NttRecoveryWorker> log) : BackgroundService
{
    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await recovery.Wait(stoppingToken);
            if (!api.Enabled)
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
                            log.LogWarning("NTT recovery deferred {Call} {Error}", lease.Id, e.GetType().Name);
                        }
                    });
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("NTT lease query failed {Error}", e.GetType().Name);
            }
        }
    }
}
