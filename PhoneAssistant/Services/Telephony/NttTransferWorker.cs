using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>通知の受信処理を待たせず、再起動時にも予約済みの発信と終話処理を回収します。</summary>
internal sealed class NttTransferWorker(NttCpaas api, NttTransfers transfers, Calls calls, IRecords records, ILogger<NttTransferWorker> log) : BackgroundService
{
    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var recovery = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!api.Enabled)
            {
                continue;
            }

            try
            {
                if (DateTimeOffset.UtcNow >= recovery)
                {
                    recovery = DateTimeOffset.UtcNow.AddMinutes(1);
                    await foreach (var call in calls.Candidates("IS_OBJECT(c.data.ntt) AND IS_NULL(c.data.ended)", stoppingToken))
                    {
                        if (call.Ntt != null && call.Transfers.LastOrDefault() is { Ntt.Phase: not "done" } attempt)
                        {
                            await transfers.Schedule(call.Id, attempt.Id, stoppingToken);
                        }
                    }

                    // ローカル保存でも未照合イベントの期限切れを回収します。
                    if (records is DiskRepository)
                    {
                        await foreach (var unused in records.List<Models.NttLeg>("nttleg", stoppingToken))
                        {
                        }
                    }
                }

                await Parallel.ForEachAsync(
                    records.List<NttTransfers.Job>("nttjob", stoppingToken),
                    new ParallelOptions { CancellationToken = stoppingToken, MaxDegreeOfParallelism = 8 },
                    async (job, ct) => await transfers.Process(job, ct));
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(error, "NTT conference reconciliation failed");
            }
        }
    }
}
