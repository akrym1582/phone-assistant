using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <content>実回線を使わず、発信から不通後の復帰までの待ちと履歴参照を検証します。</content>
public sealed partial class CallTests
{
    /// <summary>満杯時の通知は待たずに破棄し、空いた後に同じ試行を再通知できます。</summary>
    /// <returns>キューの消費を待つタスク。</returns>
    [Fact]
    public async Task TransferQueueCoalescesAndRecovers()
    {
        using var signals = new TransferSignals(new() { TransferSignalsEnabled = true });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 257; i++)
        {
            signals.Enqueue($"id{i}");
            signals.Enqueue($"id{i}");
        }

        for (var i = 0; i < 256; i++)
        {
            Assert.Equal($"id{i}", await signals.Next(timeout.Token));
        }

        signals.Enqueue("id256");
        Assert.Equal("id256", await signals.Next(timeout.Token));
    }

    /// <summary>購読前の復帰保存を取りこぼさず、古い世代と応答済みの通話は除外します。</summary>
    /// <returns>保存状態を確認するタスク。</returns>
    [Fact]
    public async Task ReturnIsReadImmediatelyAndFenced()
    {
        using var files = new TestFiles();
        using var signals = new TransferSignals(new() { TransferSignalsEnabled = true });
        var ct = TestContext.Token;
        var calls = new Calls(files.Repository);
        var now = DateTimeOffset.UtcNow;
        var transfer = new Transfer("id", "d", "t", "sales", "営業", "test", "相談", now, "busy") { Ntt = new("returning", now.AddSeconds(10)) };
        await calls.Start("NTtest", "anonymous", Publication.Initial, ct);
        await calls.Update("NTtest", old => old with { Transfers = [transfer], Segments = [new("segment", now)], Ntt = new("room", "media", "2") }, ct);
        var options = new PhoneOptions();
        using var wire = new TransferWire();
        var api = new NttCpaas(options, new Telephony(options), wire);
        var transfers = new NttTransfers(calls, files.Repository, api, NullLogger<NttTransfers>.Instance);
        signals.Returning("id");
        Assert.False(await transfers.Claim("NTtest", "id", ct, "2", "previous"));
        Assert.Null(await signals.WaitForReturn(calls, "NTtest", "id", "segment", "1", ct));
        Assert.Null(await signals.WaitForReturn(calls, "NTtest", "id", "previous", "2", ct));
        Assert.Equal(transfer, await signals.WaitForReturn(calls, "NTtest", "id", "segment", "2", ct));
        await calls.Update("NTtest", old => old with { Transfers = [transfer with { Answered = now }] }, ct);
        Assert.Null(await signals.WaitForReturn(calls, "NTtest", "id", "segment", "2", ct));
        Assert.False(await transfers.Claim("NTtest", "id", ct, "2", "segment"));
    }

    /// <summary>有効・無効で同じ事業者遅延を注入します。レポート指定時だけ負荷試験を行います。</summary>
    /// <returns>全試行と計測結果の保存を待つタスク。</returns>
    [Fact]
    public async Task TransferDispatchAndReturn()
    {
        var output = Environment.GetEnvironmentVariable("TRANSFER_BENCHMARK_REPORT");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        int[] widths = string.IsNullOrWhiteSpace(output) ? [1] : [1, 10, 30];
        var rows = new List<object>();
        foreach (var width in widths)
        {
            foreach (var enabled in new[] { false, true })
            {
                rows.Add(await MeasureBatch(width, enabled, widths.Length == 1 ? 1 : 100, limit.Token));
            }
        }

        if (!string.IsNullOrWhiteSpace(output))
        {
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(rows), limit.Token);
        }
    }

    private static async Task<object> MeasureBatch(int width, bool enabled, int count, CancellationToken ct)
    {
        var options = new PhoneOptions { TransferSignalsEnabled = enabled };
        if (int.TryParse(Environment.GetEnvironmentVariable("TRANSFER_BENCHMARK_CONCURRENCY"), out var concurrency))
        {
            options.NttTransferConcurrency = concurrency;
        }

        ConfigureNtt(options);
        var store = new TransferStore();
        var calls = new Calls(store);
        using var wire = new TransferWire();
        var api = new NttCpaas(options, new Telephony(options), wire);
        using var signals = new TransferSignals(options);
        var transfers = new NttTransfers(calls, store, api, NullLogger<NttTransfers>.Instance, signals);
        using var worker = new NttTransferWorker(api, transfers, calls, store, signals, NullLogger<NttTransferWorker>.Instance);
        await worker.StartAsync(ct);
        try
        {
            for (var offset = 0; offset < count; offset += width)
            {
                await Task.WhenAll(Enumerable.Range(offset, width).Select(Trial));
            }
        }
        finally
        {
            await worker.StopAsync(ct);
        }

        Assert.Equal(store.Times.Count, wire.Dials);
        return new
        {
            width,
            enabled,
            signals.Concurrency,
            samples = wire.Dials,
            ready = Distribution(store.Times.Values.Select(t => Stopwatch.GetElapsedTime(t.Ready, t.Start).TotalMilliseconds)),
            returning = Distribution(store.Times.Values.Select(t => Stopwatch.GetElapsedTime(t.Returning, t.Detected).TotalMilliseconds)),
            reads = store.Reads,
            writes = store.Writes,
            lists = store.Lists,
        };

        async Task Trial(int index)
        {
            var id = $"NT{index}";
            var attempt = Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            var sample = store.Times[id] = new Sample();
            var item = new Transfer(attempt, "d", "t", "sales", "営業", "+81312345678", "相談", now, "dialing") { Ntt = new("reserved", now.AddSeconds(20)) };
            await calls.Start(id, "anonymous", Publication.Initial, ct);
            await calls.Update(id, c => c with { Ntt = new($"room{index}", $"media{index}", "1"), Status = "transferring", Transfers = [item], Segments = [new("segment", now)] }, ct);
            await transfers.Activate(id, attempt, ct);
            var result = signals.WaitForReturn(calls, id, attempt, "segment", "1", ct);
            await sample.Ringing.Task.WaitAsync(ct);
            await Task.Delay(15, ct);
            var notification = JsonSerializer.SerializeToElement(new { state = "BUSY", customData = new { transferId = attempt } });
            await transfers.Notify($"childroom{index}", "CALL_FINISHED", notification, ct);
            await transfers.Notify($"childroom{index}", "CALL_FINISHED", notification, ct);
            var returned = await result;
            sample.Detected = Stopwatch.GetTimestamp();
            Assert.Equal("busy", returned?.Result);
            Assert.True(await transfers.Claim(id, attempt, ct, "1"));
            Assert.False(await transfers.Claim(id, attempt, ct, "1"));
        }

        static double[] Distribution(IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            return [.. new[] { 0.5, 0.95, 0.99, 1 }.Select(q => Math.Round(sorted[(int)Math.Ceiling(q * sorted.Length) - 1], 2))];
        }
    }

    private sealed class Sample
    {
        public long Ready { get; set; }

        public long Start { get; set; }

        public long Returning { get; set; }

        public long Detected { get; set; }

        public TaskCompletionSource Ringing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class TransferWire : HttpMessageHandler, IHttpClientFactory
    {
        private int dials;

        public int Dials => dials;

        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(5, cancellationToken);
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref dials);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { call = new { id = "child" + request.RequestUri!.AbsolutePath.Split('/')[4] } }) };
            }

            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { state = "ESTABLISHED" }) };
        }
    }

    private sealed class TransferStore : IRecords
    {
        private readonly ConcurrentDictionary<(string Kind, string Id), object> data = new();
        private int reads;
        private int writes;
        private int lists;

        public int Reads => reads;

        public int Writes => writes;

        public int Lists => lists;

        public ConcurrentDictionary<string, Sample> Times { get; } = new();

        public Task<T?> Read<T>(string kind, string id, CancellationToken ct)
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(data.TryGetValue((kind, id), out var item) ? (T?)item : default);
        }

        public Task<T> Update<T>(string kind, string id, Func<T?, T> change, CancellationToken ct)
            where T : class
        {
            lock (data)
            {
                var old = data.GetValueOrDefault((kind, id));
                var updated = change(old as T);
                if (!ReferenceEquals(updated, old))
                {
                    Interlocked.Increment(ref writes);
                    data[(kind, id)] = updated;
                    if (updated is CallRecord call && call.Transfers.LastOrDefault()?.Ntt is { } state)
                    {
                        var sample = Times[id];
                        switch (state.Phase)
                        {
                            case "ready" when state.Next == null:
                                sample.Ready = Stopwatch.GetTimestamp();
                                break;
                            case "ready":
                                sample.Start = Stopwatch.GetTimestamp();
                                break;
                            case "ringing":
                                sample.Ringing.TrySetResult();
                                break;
                            case "returning" when state.Next == null:
                                sample.Returning = Stopwatch.GetTimestamp();
                                break;
                        }
                    }
                }

                return Task.FromResult(updated);
            }
        }

        public IAsyncEnumerable<T> List<T>(string kind, CancellationToken ct)
        {
            Interlocked.Increment(ref lists);
            return data.Where(pair => pair.Key.Kind == kind).Select(pair => (T)pair.Value).ToAsyncEnumerable();
        }

        public Task<AuditEntry[]> AuditPage(string before, CancellationToken ct) => throw new NotSupportedException();

        public Task Delete(string kind, string id, CancellationToken ct)
        {
            data.TryRemove((kind, id), out _);
            return Task.CompletedTask;
        }
    }
}
