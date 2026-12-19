using System.Text.Json;
using System.Threading.Channels;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>
/// 受電中の音声と文字起こしを短い区間に分けて保存します。ストレージが一時的に遅くなっても、通話で受け取る処理と保存を分けます。
/// </summary>
/// <param name="calls">文字起こしや保存状況を反映する履歴サービス。</param>
/// <param name="records">通話ごとの保存期限を保管するストア。</param>
/// <param name="audio">音声と文字起こしの断片を保管するストア。</param>
/// <param name="log">保存できない区間を運用者へ伝えるログ。</param>
public sealed class RecordingWriter(
    Calls calls, IRecords records, IAudioStore audio, ILogger<RecordingWriter> log)
{
    /// <summary>
    /// 続いている同じ話者の発話をまとめます。毎回の文字起こし断片が別の発話として表示されるのを防ぎ、話者やセッションが変われば境界を残します。
    /// </summary>
    /// <param name="existing">履歴へ反映済みの発話。</param>
    /// <param name="additions">受信順に並べた新しい発話断片。</param>
    /// <returns>画面表示や復元で使う発話の一覧。</returns>
    public static Transcript[] Merge(Transcript[] existing, Transcript[] additions)
    {
        var result = existing.ToList();
        foreach (var item in additions)
        {
            var previous = result.LastOrDefault();
            if (previous is not null && previous.Speaker == item.Speaker && previous.Segment == item.Segment
                && item.At <= previous.Until.AddMilliseconds(750) && item.At >= previous.At)
            {
                result[^1] = previous with { Text = previous.Text + item.Text, Until = item.Until > previous.Until ? item.Until : previous.Until };
            }
            else
            {
                result.Add(item);
            }
        }

        return [.. result];
    }

    /// <summary>
    /// 通話の保存期限を登録します。期限情報を別に持つことで、通話履歴が先に消えても録音を削除できます。
    /// </summary>
    /// <param name="call">着信時に決定した保存期間を持つ通話。</param>
    /// <param name="ct">期限の登録を中止するためのトークン。</param>
    /// <returns>期限を記録するまでのタスク。</returns>
    public async Task Register(CallRecord call, CancellationToken ct) =>
        await records.Update<RecordingExpiry>("expiry", call.Id, old => old ?? new(call.Id, call.Started.AddDays(call.RetentionDays)), ct);

    /// <summary>
    /// 一つの Twilio 接続に対する保存を開始します。返された書き込み口へ、音声と文字起こしを受信順に渡せます。
    /// </summary>
    /// <param name="call">録音の許可と識別子を持つ通話。</param>
    /// <param name="segment">再接続前後を区別する録音区間の識別子。</param>
    /// <param name="seconds">録音チャンクを永続化する目安の秒数。</param>
    /// <returns>送受信側が保存イベントを渡すための書き込み口。</returns>
    public Capture Begin(CallRecord call, string segment, int seconds)
    {
        var capture = new Capture(call.Record && calls.RecordingConfigured);
        capture.Completion = Persist(call.Id, call.MediaGeneration, segment, seconds, capture);
        return capture;
    }

    private async Task Persist(string call, string? generation, string segment, int seconds, Capture capture)
    {
        var reader = capture.Events.Reader;
        var sequence = 0;
        var heartbeat = DateTimeOffset.UtcNow;
        while (true)
        {
            await capture.Signal.WaitAsync(TimeSpan.FromSeconds(seconds));
            List<CaptureEvent> events = [];
            while (reader.TryRead(out var item))
            {
                events.Add(item);
            }

            if (events.Count > 0)
            {
                var batch = sequence++;
                try
                {
                    await SaveWithRetry(call, generation, segment, batch, events);
                }
                catch (Exception e)
                {
                    log.LogError(e, "Recording batch {Batch} could not be saved for {Call}", batch, call);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try
                    {
                        await calls.Update(
                            call,
                            old => old with
                            {
                                Partial = true,
                                PartialFromRecovery = false,
                                RecordingReady = false,
                                Disconnects = [.. old.Disconnects, new(segment, "storage", DateTimeOffset.UtcNow, "保存に失敗した区間があります。")],
                            },
                            timeout.Token);
                    }
                    catch (Exception markError)
                    {
                        log.LogError(markError, "Recording failure could not be recorded for {Call}", call);
                    }
                }
            }

            if (DateTimeOffset.UtcNow - heartbeat > TimeSpan.FromSeconds(20))
            {
                heartbeat = DateTimeOffset.UtcNow;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await calls.Update(call, old => old.Ended is null && old.MediaGeneration == generation ? old with { Updated = heartbeat } : old, timeout.Token);
                }
                catch (Exception e)
                {
                    log.LogWarning(e, "Could not refresh recording activity for {Call}", call);
                }
            }

            if (reader.Completion.IsCompleted)
            {
                return;
            }
        }
    }

    private async Task SaveWithRetry(string call, string? generation, string segment, int batch, List<CaptureEvent> events)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await AiRecording.Save(audio, $"{call}/{segment}", batch, events, timeout.Token);
                foreach (var track in events.Where(e => e.Frame is not null && e.Track == "playback").GroupBy(e => e.Track))
                {
                    var chunk = new AudioChunk(segment, track.Key, batch, track.Select(e => e.Frame!).ToArray());
                    await audio.Put($"{call}/{segment}/{batch:D8}-{track.Key}.json", JsonSerializer.SerializeToUtf8Bytes(chunk, DataJson.Options), timeout.Token);
                }

                var transcriptions = events.Where(e => e.Transcript is not null).Select(e => e.Transcript!).ToArray();
                if (transcriptions.Length > 0)
                {
                    await audio.Put(
                        $"{call}/{segment}/{batch:D8}-transcripts.json",
                        JsonSerializer.SerializeToUtf8Bytes(transcriptions, DataJson.Options),
                        timeout.Token);
                }

                await calls.Update(
                    call,
                    old => old.MediaGeneration != generation || old.DurableBatches.GetValueOrDefault(segment, -1) >= batch ? old : old with
                    {
                        Transcripts = old.Ended is null ? Merge(old.Transcripts, transcriptions) : old.Transcripts,
                        DurableBatches = new(old.DurableBatches) { [segment] = batch },
                        RecordingReady = false,
                        Partial = old.Partial || events.Any(e => e.Frame?.State == "missing"),
                        PartialFromRecovery = old.PartialFromRecovery && !events.Any(e => e.Frame?.State == "missing"),
                    },
                    timeout.Token);
                return;
            }
            catch (Exception) when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)));
            }
        }
    }

    /// <summary>
    /// 音声中継からストレージへイベントを渡すための書き込み口です。容量を超えたときには中継を止めず、欠落したことを履歴へ通知できます。
    /// </summary>
    /// <param name="record">この接続で音声を保存するかどうか。文字起こしは音声とは別に扱います。</param>
    public sealed class Capture(bool record)
    {
        private int dropped;

        /// <summary>
        /// Gets the task that finishes after pending recording work is saved.
        /// </summary>
        /// <remarks>
        /// 書き込み口を閉じた後、引き受けたイベントの保存処理が終わるまで待つタスクを取得します。
        /// </remarks>
        public Task Completion { get; internal set; } = Task.CompletedTask;

        /// <summary>
        /// Gets a value indicating whether any events could not be queued for storage.
        /// </summary>
        /// <remarks>
        /// 保存待ちの容量が足りず、受け付けられなかったイベントがあるかどうかを取得します。部分録音の判定に使います。
        /// </remarks>
        public bool Dropped => Volatile.Read(ref dropped) != 0;

        /// <summary>Gets the flush signal. 保存処理に発話の境界を知らせます。</summary>
        internal SemaphoreSlim Signal { get; } = new(0, 1);

        /// <summary>
        /// Gets the bounded queue shared with the background writer.
        /// </summary>
        /// <remarks>
        /// 音声中継と保存処理を分ける容量付きのキューを取得します。利用側は公開の書き込みメソッドから登録します。
        /// </remarks>
        internal Channel<CaptureEvent> Events { get; } = Channel.CreateBounded<CaptureEvent>(8000);

        /// <summary>
        /// 音声または再生確認のイベントを保存待ちにします。音声録音が無効の通話ではこのトラックを保存しません。
        /// </summary>
        /// <param name="track">発信者、AI 音声、AI 再生確認のいずれかを示すトラック。</param>
        /// <param name="frame">時刻と音声または再生状態を持つフレーム。</param>
        public void Audio(string track, AudioFrame frame)
        {
            if (record)
            {
                Write(new(track, frame, null));
            }
        }

        /// <summary>
        /// 発話の断片を保存待ちにします。文字起こしには話者とセッションを示す情報を含めます。
        /// </summary>
        /// <param name="transcript">AzureLive が通知した発話断片。</param>
        public void Transcript(Transcript transcript) => Write(new(string.Empty, null, transcript));

        /// <summary>
        /// この接続から新しいイベントが来ないことを知らせます。保存済みかは完了タスクで確認できます。
        /// </summary>
        public void Complete()
        {
            Events.Writer.TryComplete();
            Flush();
        }

        /// <summary>発話の確定時にチャンクの通常保存時刻を待たずに書き出します。</summary>
        internal void Flush()
        {
            lock (Signal)
            {
                if (Signal.CurrentCount == 0)
                {
                    Signal.Release();
                }
            }
        }

        private void Write(CaptureEvent item)
        {
            if (!Events.Writer.TryWrite(item))
            {
                Interlocked.Exchange(ref dropped, 1);
            }
        }
    }

    /// <summary>
    /// 保存キューで同じ順序を保つためのイベントです。音声系とテキスト系のどちらを含むかは内容で分かります。
    /// </summary>
    /// <param name="Track">音声系イベントが属するトラック。</param>
    /// <param name="Frame">音声または再生状態のフレーム。</param>
    /// <param name="Transcript">文字起こしイベントの場合の発話断片。</param>
    internal sealed record CaptureEvent(string Track, AudioFrame? Frame, Transcript? Transcript);
}
