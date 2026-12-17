using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>通知の受信処理を待たせず、再起動時にも予約済みの発信と終話処理を回収します。</summary>
internal sealed class NttTransferWorker(NttCpaas api, NttTransfers transfers, Calls calls, IRecords records, TransferSignals signals, ILogger<NttTransferWorker> log) : BackgroundService
{
    private readonly SemaphoreSlim slots = new(signals.Concurrency, signals.Concurrency);

    /// <inheritdoc/>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        signals.Enabled
            ? Task.WhenAll(Scan(stoppingToken), Dispatch(stoppingToken))
            : Scan(stoppingToken);

    private async Task Dispatch(CancellationToken ct)
    {
        await Parallel.ForEachAsync(
            Enumerable.Range(0, signals.Concurrency),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = signals.Concurrency },
            async (_, token) =>
            {
                while (!token.IsCancellationRequested)
                {
                    var id = await signals.Next(token);
                    if (api.Enabled)
                    {
                        await Process(id, null, token);
                    }
                }
            });
    }

    private async Task Process(string id, NttTransfers.Job? snapshot, CancellationToken ct)
    {
        await slots.WaitAsync(ct);
        try
        {
            var job = snapshot ?? await records.Read<NttTransfers.Job>("nttjob", id, ct);
            if (job != null)
            {
                await transfers.Process(job, ct);
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("NTT transfer deferred {Error}", error.GetType().Name);
        }
        finally
        {
            slots.Release();
        }
    }

    private async Task Scan(CancellationToken stoppingToken)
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
                    new ParallelOptions { CancellationToken = stoppingToken, MaxDegreeOfParallelism = signals.Concurrency },
                    async (job, ct) => await Process(job.Attempt, job, ct));
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("NTT conference reconciliation failed {Error}", error.GetType().Name);
            }
        }
    }
}
