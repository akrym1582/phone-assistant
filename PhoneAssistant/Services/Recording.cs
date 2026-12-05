using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

public sealed class Calls(IRecords records)
{
    public Task<CallRecord> Start(string id, string from, Publication settings, CancellationToken ct) =>
        records.Update<CallRecord>("call", id, old => old ?? new(id, from, DateTimeOffset.UtcNow, settings.Id, settings.KnowledgeVersion)
        {
            RetentionDays = settings.Settings.RetentionDays,
            Record = settings.Settings.Record,
        }, ct);

    public Task<CallRecord?> Get(string id, CancellationToken ct) => records.Read<CallRecord>("call", id, ct);
    public IAsyncEnumerable<CallRecord> List(CancellationToken ct) => records.List<CallRecord>("call", ct);

    public Task<CallRecord> Update(string id, Func<CallRecord, CallRecord> change, CancellationToken ct) =>
        records.Update<CallRecord>("call", id, old =>
        {
            if (old is null)
            {
                throw new InvalidOperationException("Unknown call.");
            }

            var next = change(old);
            return ReferenceEquals(old, next) ? old : next with { Updated = DateTimeOffset.UtcNow };
        }, ct);
}

public sealed class RecordingWriter(
    Calls calls, IRecords records, IAudioStore audio, ILogger<RecordingWriter> log)
{
    public async Task Register(CallRecord call, CancellationToken ct) =>
        await records.Update<Expiry>("expiry", call.Id, old => old ?? new(call.Id, call.Started.AddDays(call.RetentionDays)), ct);

    public Capture Begin(CallRecord call, string segment, int seconds)
    {
        var capture = new Capture(call.Record);
        capture.Completion = Persist(call.Id, segment, seconds, capture.Events.Reader);
        return capture;
    }

    private async Task Persist(string call, string segment, int seconds, ChannelReader<CaptureEvent> reader)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
        var sequence = 0;
        var heartbeat = DateTimeOffset.UtcNow;
        while (await timer.WaitForNextTickAsync())
        {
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
                    await SaveWithRetry(call, segment, batch, events);
                }
                catch (Exception e)
                {
                    log.LogError(e, "Recording batch {Batch} could not be saved for {Call}", batch, call);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try
                    {
                        await calls.Update(call, old => old with
                        {
                            Partial = true,
                            RecordingReady = false,
                            Disconnects = [.. old.Disconnects, new(segment, "storage", DateTimeOffset.UtcNow, "保存に失敗した区間があります。")],
                        }, timeout.Token);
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
                    await calls.Update(call, old => old.Ended is null ? old with { Updated = heartbeat } : old, timeout.Token);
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

    private async Task SaveWithRetry(string call, string segment, int batch, List<CaptureEvent> events)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                foreach (var track in events.Where(e => e.Frame is not null).GroupBy(e => e.Track))
                {
                    var chunk = new AudioChunk(segment, track.Key, batch, track.Select(e => e.Frame!).ToArray());
                    await audio.Put($"{call}/{segment}/{batch:D8}-{track.Key}.json", JsonSerializer.SerializeToUtf8Bytes(chunk, DataJson.Options), timeout.Token);
                }

                var transcriptions = events.Where(e => e.Transcript is not null).Select(e => e.Transcript!).ToArray();
                if (transcriptions.Length > 0)
                {
                    await audio.Put($"{call}/{segment}/{batch:D8}-transcripts.json",
                        JsonSerializer.SerializeToUtf8Bytes(transcriptions, DataJson.Options), timeout.Token);
                }

                await calls.Update(call, old => old.DurableBatches.GetValueOrDefault(segment, -1) >= batch ? old : old with
                {
                    Transcripts = Merge(old.Transcripts, transcriptions),
                    DurableBatches = new(old.DurableBatches) { [segment] = batch },
                    Partial = old.Partial || events.Any(e => e.Frame?.State == "missing"),
                }, timeout.Token);
                return;
            }
            catch (Exception) when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)));
            }
        }
    }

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

    public sealed record Expiry(string Id, DateTimeOffset At);

    public sealed class Capture(bool record)
    {
        private int dropped;
        internal Channel<CaptureEvent> Events { get; } = Channel.CreateBounded<CaptureEvent>(8000);
        public Task Completion { get; internal set; } = Task.CompletedTask;
        public bool Dropped => Volatile.Read(ref dropped) != 0;

        public void Audio(string track, AudioFrame frame)
        {
            if (record)
            {
                Write(new(track, frame, null));
            }
        }

        public void Transcript(Transcript transcript) => Write(new("", null, transcript));
        public void Complete() => Events.Writer.TryComplete();

        private void Write(CaptureEvent item)
        {
            if (!Events.Writer.TryWrite(item))
            {
                Interlocked.Exchange(ref dropped, 1);
            }
        }
    }

    internal sealed record CaptureEvent(string Track, AudioFrame? Frame, Transcript? Transcript);
}

public sealed class RecordingRecovery(Calls calls, IRecords records, IAudioStore audio, ILogger<RecordingRecovery> log) : BackgroundService
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> locks = new();

    public async Task Recover(string id, CancellationToken ct)
    {
        var gate = locks.GetOrAdd(id, _ => new(1));
        await gate.WaitAsync(ct);
        try
        {
            var call = await calls.Get(id, ct);
            if (call is null || call.Ended is null || call.RecordingReady)
            {
                return;
            }

            List<TimeRange> ranges = [];
            List<Transcript> transcripts = [];
            HashSet<string> available = [];
            foreach (var segment in call.Segments.OrderBy(segment => segment.Started))
            {
                Dictionary<long, AudioFrame> caller = [];
                Dictionary<long, AudioFrame> assistant = [];
                Dictionary<long, AudioFrame> states = [];
                await foreach (var key in audio.List($"{id}/{segment.Id}/", ct))
                {
                    if (!key.EndsWith(".json", StringComparison.Ordinal) || await audio.Get(key, ct) is not { } bytes)
                    {
                        continue;
                    }

                    if (key.EndsWith("-transcripts.json", StringComparison.Ordinal))
                    {
                        transcripts.AddRange(JsonSerializer.Deserialize<Transcript[]>(bytes, DataJson.Options)!);
                        continue;
                    }

                    var chunk = JsonSerializer.Deserialize<AudioChunk>(bytes, DataJson.Options)!;
                    var track = chunk.Track switch { "caller" => caller, "assistant" => assistant, _ => states };
                    foreach (var frame in chunk.Frames)
                    {
                        track.TryAdd(frame.Index, frame);
                    }
                }

                if (caller.Count + assistant.Count == 0)
                {
                    if (call.Record)
                    {
                        ranges.Add(new(segment.Started, segment.Ended ?? call.Ended.Value, "missing", "caller"));
                    }

                    continue;
                }

                if (caller.Count > 0 && caller.Values.Max(f => f.At.AddMilliseconds(f.Bytes.Length / 8.0)) is var last &&
                    (segment.Ended ?? call.Ended.Value) - last > TimeSpan.FromMilliseconds(60))
                {
                    ranges.Add(new(last, segment.Ended ?? call.Ended.Value, "missing", "caller"));
                }

                var ordered = caller.Values.OrderBy(f => f.At).ToArray();
                var cursor = segment.Started;
                foreach (var frame in ordered)
                {
                    if (frame.At - cursor > TimeSpan.FromMilliseconds(2))
                    {
                        AppendRange(ranges, cursor, frame.At, "missing", "caller");
                    }

                    cursor = frame.At.AddMilliseconds(frame.Bytes.Length / 8.0);
                    AppendRange(ranges, frame.At, cursor, frame.State, "caller");
                }

                foreach (var frame in assistant.Values.OrderBy(f => f.At))
                {
                    var state = states.GetValueOrDefault(frame.Index)?.State ?? frame.State;
                    AppendRange(ranges, frame.At, frame.At.AddMilliseconds(frame.Bytes.Length / 8.0), state, "assistant");
                }

                await audio.Put($"{id}/{segment.Id}/playback.wav", Wave(segment.Started, caller.Values, assistant.Values), ct);
                available.Add(segment.Id);
            }

            await calls.Update(id, old => old with
            {
                Ranges = [.. ranges.OrderBy(range => range.From)],
                Partial = old.Partial || ranges.Any(r => r.Kind is "missing" or "sent" or "cleared"),
                Segments = [.. old.Segments.Select(segment => segment with { Available = available.Contains(segment.Id) })],
                RecordingReady = true,
                Transcripts = transcripts.Count > 0 ? RecordingWriter.Merge([], [.. transcripts.OrderBy(t => t.At)]) : old.Transcripts,
            }, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    public static byte[] Wave(DateTimeOffset start, IEnumerable<AudioFrame> caller, IEnumerable<AudioFrame> assistant)
    {
        static int Offset(DateTimeOffset beginning, DateTimeOffset frame) => Math.Max(0, (int)Math.Round((frame - beginning).TotalMilliseconds * 8));
        var tracks = new[] { caller.ToArray(), assistant.ToArray() };
        var samples = tracks.SelectMany(t => t).Select(f => Offset(start, f.At) + f.Bytes.Length).DefaultIfEmpty().Max();
        var sound = new byte[checked(samples * 4)];
        for (var channel = 0; channel < 2; channel++)
        {
            foreach (var frame in tracks[channel])
            {
                var offset = (Offset(start, frame.At) * 4) + (channel * 2);
                foreach (var value in frame.Bytes)
                {
                    var sample = AudioCodec.Decode([value], Codec.Pcmu);
                    sound[offset] = (byte)sample;
                    sound[offset + 1] = (byte)(sample >> 8);
                    offset += 4;
                }
            }
        }

        using var output = new MemoryStream(44 + sound.Length);
        using var writer = new BinaryWriter(output, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + sound.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(8000);
        writer.Write(32000);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(sound.Length);
        writer.Write(sound);
        return output.ToArray();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                await foreach (var expiry in records.List<RecordingWriter.Expiry>("expiry", stoppingToken))
                {
                    if (expiry.At <= now)
                    {
                        await foreach (var key in audio.List(expiry.Id + "/", stoppingToken))
                        {
                            await audio.Delete(key, stoppingToken);
                        }

                        await records.Delete("call", expiry.Id, stoppingToken);
                        await records.Delete("expiry", expiry.Id, stoppingToken);
                    }
                }

                await foreach (var record in calls.List(stoppingToken))
                {
                    if (record.Ended is null && now - record.Updated > (record.Status is "transferring" or "human_connected" ? TimeSpan.FromHours(4) : TimeSpan.FromMinutes(2)))
                    {
                        await calls.Update(record.Id, old => old.Updated != record.Updated ? old : old with
                        {
                            Status = "interrupted", Ended = old.Updated, Partial = true,
                            Disconnects = [.. old.Disconnects, new(old.Segments.LastOrDefault()?.Id ?? "", "app", old.Updated, "接続の終了通知を受信できませんでした。")],
                        }, stoppingToken);
                    }

                    if (!record.RecordingReady && record.Ended is { } ended && (record.Segments.All(s => s.Ended is not null) || now - ended > TimeSpan.FromSeconds(30)))
                    {
                        await Recover(record.Id, stoppingToken);
                    }
                }
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(e, "Recording recovery will retry");
            }
        }
    }

    private static void AppendRange(List<TimeRange> ranges, DateTimeOffset from, DateTimeOffset to, string kind, string track)
    {
        if (ranges.LastOrDefault() is { } last && last.Kind == kind && last.Track == track && Math.Abs((from - last.To).TotalMilliseconds) <= 2)
        {
            ranges[^1] = last with { To = to };
        }
        else
        {
            ranges.Add(new(from, to, kind, track));
        }
    }
}
