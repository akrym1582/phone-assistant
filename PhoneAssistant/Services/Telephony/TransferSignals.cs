using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>通知は履歴を読むきっかけにだけ使います。欠落しても定期照合を継続します。</summary>
public sealed class TransferSignals : IDisposable
{
    private readonly Channel<string> ready = Channel.CreateBounded<string>(256);
    private readonly ConcurrentDictionary<string, long> pending = new();
    private readonly ConcurrentDictionary<string, Subscription> subscriptions = new();
    private readonly OperatorSignals? remote;

    /// <summary>Initializes a new instance of the <see cref="TransferSignals"/> class.</summary>
    /// <remarks>分散構成では別のインスタンスで保存した復帰通知も受け取ります。</remarks>
    /// <param name="options">即時通知の利用設定。</param>
    /// <param name="remote">音声を含まないインスタンス間の通知経路。</param>
    public TransferSignals(PhoneOptions options, OperatorSignals? remote = null)
    {
        Enabled = options.TransferSignalsEnabled;
        Concurrency = Math.Clamp(options.NttTransferConcurrency, 1, 32);
        if (Enabled && remote != null)
        {
            this.remote = remote;
            remote.Wake += Wake;
        }
    }

    /// <summary>Gets a value indicating whether immediate notifications are enabled.</summary>
    internal bool Enabled { get; }

    /// <summary>Gets the maximum number of simultaneous transfer jobs.</summary>
    internal int Concurrency { get; }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (remote != null)
        {
            remote.Wake -= Wake;
        }

        ready.Writer.TryComplete();
    }

    /// <summary>同じ試行の待機中の起床依頼をまとめます。満杯なら定期照合に委ねます。</summary>
    /// <param name="id">保存を確認した試行。</param>
    internal void Enqueue(string id)
    {
        if (Enabled && pending.TryAdd(id, Stopwatch.GetTimestamp()) && !ready.Writer.TryWrite(id))
        {
            pending.TryRemove(id, out _);
            TransferMetrics.Mark("queue.full");
        }
    }

    /// <summary>処理枠が空いたときだけ次の通知を取り出します。</summary>
    /// <param name="ct">監視の停止。</param>
    /// <returns>履歴から再取得すべき試行。</returns>
    internal async ValueTask<string> Next(CancellationToken ct)
    {
        var id = await ready.Reader.ReadAsync(ct);
        if (pending.TryRemove(id, out var start))
        {
            TransferMetrics.Elapsed("queue.wait", start);
        }

        return id;
    }

    /// <summary>復帰を保存した後に、同じ試行を待つ音声担当へ通知します。</summary>
    /// <param name="id">転送試行。</param>
    internal void Returning(string id)
    {
        if (Enabled)
        {
            Wake(id);
            remote?.Publish(id);
        }
    }

    /// <summary>最初の履歴読込より先に購読を登録します。</summary>
    /// <param name="id">転送試行。</param>
    /// <returns>待機終了時に解放する購読。</returns>
    internal Subscription Subscribe(string id)
    {
        var subscription = new Subscription(this, id);
        if (Enabled)
        {
            subscriptions[id] = subscription;
        }

        return subscription;
    }

    /// <summary>通知は契機だけに使い、同じ世代の未応答の試行だけを音声処理へ返します。</summary>
    /// <param name="calls">保存済みの着信履歴。</param>
    /// <param name="call">着信履歴のキー。</param>
    /// <param name="attempt">同意を確認した試行。</param>
    /// <param name="segment">転送前の録音区間。</param>
    /// <param name="generation">接続を担当している世代。</param>
    /// <param name="ct">音声処理の中止。</param>
    /// <returns>復帰権を取りに行く試行。別の担当者が処理する場合は空。</returns>
    internal async Task<Transfer?> WaitForReturn(Calls calls, string call, string attempt, string segment, string? generation, CancellationToken ct)
    {
        using var listener = Subscribe(attempt);
        var readNow = Enabled;
        while (true)
        {
            if (!readNow)
            {
                await listener.Wait(ct);
            }

            readNow = false;
            var current = await TransferMetrics.Measure("return.read", () => calls.Get(call, ct));
            var item = current?.Transfers.LastOrDefault();
            if (current == null || current.Ended != null || current.MediaGeneration != generation || current.Segments.LastOrDefault()?.Id != segment || item?.Id != attempt || item.Answered != null ||
                item.Ntt is not { } state || state.Phase is "done" or "closing" or "recovering" or "alert" || current.Status == "ntt_connecting")
            {
                return null;
            }

            if (state.Phase == "returning")
            {
                TransferMetrics.Mark("return.detected");
                return item;
            }
        }
    }

    private void Wake(string id)
    {
        if (subscriptions.TryGetValue(id, out var listener))
        {
            listener.Signal();
        }
    }

    /// <summary>通知が重なっても未読の起床は一つだけ保持します。</summary>
    /// <param name="owner">登録元。</param>
    /// <param name="id">転送試行。</param>
    internal sealed class Subscription(TransferSignals owner, string id) : IDisposable
    {
        private readonly Channel<bool> wake = Channel.CreateBounded<bool>(1);

        /// <inheritdoc/>
        public void Dispose() => owner.subscriptions.TryRemove(new KeyValuePair<string, Subscription>(id, this));

        /// <summary>送信側は購読者の実行を待ちません。</summary>
        internal void Signal() => wake.Writer.TryWrite(true);

        /// <summary>通知が届かない場合も元の周期で再照合します。</summary>
        /// <param name="ct">音声接続の中止。</param>
        /// <returns>通知または確認期限までの待機。</returns>
        internal async Task Wait(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(250);
            try
            {
                await wake.Reader.ReadAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 定期照合。
            }
        }
    }
}
