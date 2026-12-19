using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>
/// 録音断片から再生ファイルを復元し、保存期限を過ぎた通話データを削除します。アプリが再起動しても永続化済みのチャンクから再開できます。
/// </summary>
/// <param name="calls">終了の判断や復元結果の反映に使う通話履歴。</param>
/// <param name="records">通話単位の保存期限を持つストア。</param>
/// <param name="audio">復元元の断片と生成した WAV の保管先。</param>
/// <param name="log">復元に失敗して再試行するときの運用ログ。</param>
/// <param name="options">担当者の文字起こしに使う Speech 接続先の有無を確認します。</param>
public sealed class RecordingRecovery(Calls calls, IRecords records, IAudioStore audio, ILogger<RecordingRecovery> log, PhoneOptions? options = null) : BackgroundService
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> locks = new();

    /// <summary>
    /// 発信者と AI の音声を左右のチャンネルに配置し、ブラウザーで再生できる WAV にします。欠落箇所で後ろの音声がずれないよう、フレームの時刻を基準に配置します。
    /// </summary>
    /// <param name="start">波形の先頭に対応する録音区間の開始時刻。</param>
    /// <param name="caller">左に配置する発信者の音声フレーム。</param>
    /// <param name="assistant">右に配置する AI の音声フレーム。</param>
    /// <returns>ヘッダーを含む 8 kHz のステレオ WAV。</returns>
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

        return Stereo(sound, 8000);
    }

    /// <summary>
    /// 終了済みの通話を調べ、残っているチャンクから再生ファイルと欠落の情報を組み立てます。復元が完了した通話には再実行しても同じ結果を残します。
    /// </summary>
    /// <param name="id">復元する元の着信の CallSid。</param>
    /// <param name="ct">復元または保存を中止するためのトークン。</param>
    /// <returns>再生ファイルと通話履歴の更新を待つタスク。</returns>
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

            if (call.Record && DateTimeOffset.UtcNow - call.Ended < TimeSpan.FromSeconds(30) &&
                call.Transfers.Any(t => t.WebIdentity != null && t.Answered != null &&
                    !call.DurableBatches.Any(p => p.Key.StartsWith($"web-{t.Id}-", StringComparison.Ordinal) && p.Value < 0)))
            {
                return;
            }

            List<TimeRange> ranges = [];
            List<Transcript> transcripts = [];
            HashSet<string> available = [];
            Dictionary<string, string> streamed = [];
            var revision = Guid.NewGuid().ToString("N");
            foreach (var segment in call.Segments.OrderBy(segment => segment.Started))
            {
                if (segment.OperatorAudio && call.Transfers.Any(t => t.Id == segment.Id && t.WebIdentity != null))
                {
                    if (!call.Record || !calls.RecordingConfigured)
                    {
                        continue;
                    }

                    var chunks = RecordingWave.Chunks(call, segment);
                    if (chunks.Values.Any(value => value > RecordingOpus.Marker))
                    {
                        RecordingWave.Describe(call, segment, chunks, ranges);
                        streamed.Add(segment.Id, RecordingWave.Prefix + revision);
                        available.Add(segment.Id);
                    }
                    else if (await LegacyWave(call, segment, chunks, ranges, ct) is { } wav)
                    {
                        await audio.Put((segment with { PlaybackRevision = revision }).PlaybackKey(id), wav, ct);
                        available.Add(segment.Id);
                    }

                    continue;
                }

                Dictionary<(int Channel, long Index), AiRecording.Part> parts = [];
                Dictionary<(int Channel, long Index), AiRecording.SliceInfo> legacy = [];
                Dictionary<long, AudioFrame> caller = [];
                Dictionary<long, AudioFrame> assistant = [];
                Dictionary<long, AudioFrame> states = [];
                await foreach (var key in audio.List($"{id}/{segment.Id}/", ct))
                {
                    if (Path.GetFileName(key).StartsWith("map-", StringComparison.Ordinal) ||
                        !key.EndsWith(".json", StringComparison.Ordinal) || await audio.Get(key, ct) is not { } bytes)
                    {
                        continue;
                    }

                    if (key.EndsWith("-transcripts.json", StringComparison.Ordinal))
                    {
                        transcripts.AddRange(JsonSerializer.Deserialize<Transcript[]>(bytes, DataJson.Options)!);
                        continue;
                    }

                    if (!call.Record || !calls.RecordingConfigured)
                    {
                        continue;
                    }

                    if (key.EndsWith("-frames.json", StringComparison.Ordinal))
                    {
                        foreach (var part in JsonSerializer.Deserialize<AiRecording.Part[]>(bytes, DataJson.Options)!)
                        {
                            parts.TryAdd((part.Channel, part.Index), part);
                        }

                        continue;
                    }

                    var chunk = JsonSerializer.Deserialize<AudioChunk>(bytes, DataJson.Options)!;
                    var track = chunk.Track switch { "caller" => caller, "assistant" => assistant, _ => states };
                    for (var i = 0; i < chunk.Frames.Length; i++)
                    {
                        var frame = chunk.Frames[i];
                        if (track.TryAdd(frame.Index, frame) && track != states && frame.Bytes.Length > 0)
                        {
                            var channel = track == caller ? 0 : 1;
                            var target = Math.Max(0, (int)Math.Round((frame.At - segment.Started).TotalMilliseconds * 8));
                            legacy.Add((channel, frame.Index), new(Path.GetFileName(key), channel, 0, target * 2, frame.Bytes.Length * 2, i));
                        }
                    }
                }

                if (parts.Count > 0)
                {
                    var version = AiRecording.Prefix + revision;

                    // 旧形式のフレームは元の JSON を参照し、同一連番を二重に再生しない。
                    foreach (var (channel, index) in parts.Keys)
                    {
                        (channel == 0 ? caller : assistant).Remove(index);
                        legacy.Remove((channel, index));
                    }

                    var map = AiRecording.Map(segment.Started, parts.Values).Concat(legacy.Values).ToArray();
                    await audio.Put($"{id}/{segment.Id}/map-{version}.json", JsonSerializer.SerializeToUtf8Bytes(map, DataJson.Options), ct);
                    streamed.Add(segment.Id, version);
                    available.Add(segment.Id);
                }

                if (caller.Count + assistant.Count + parts.Count == 0)
                {
                    if (call.Record)
                    {
                        ranges.Add(new(segment.Started, segment.Ended ?? call.Ended.Value, "missing", "caller"));
                    }

                    continue;
                }

                var incoming = parts.Values.Where(p => p.Channel == 0).Concat(caller.Values.Select(f => Legacy(f, 0))).OrderBy(p => p.At).ToArray();
                if (incoming.Length > 0 && incoming.Max(f => f.At.AddMilliseconds(f.Count / 8.0)) is var last &&
                    (segment.Ended ?? call.Ended.Value) - last > TimeSpan.FromMilliseconds(60))
                {
                    ranges.Add(new(last, segment.Ended ?? call.Ended.Value, "missing", "caller"));
                }

                static AiRecording.Part Legacy(AudioFrame frame, int channel) =>
                    new(0, channel, 0, frame.Index, frame.At, frame.Bytes.Length, frame.State);

                var cursor = segment.Started;
                foreach (var frame in incoming)
                {
                    if (frame.At - cursor > TimeSpan.FromMilliseconds(2))
                    {
                        AppendRange(ranges, cursor, frame.At, "missing", "caller");
                    }

                    cursor = frame.At.AddMilliseconds(frame.Count / 8.0);
                    AppendRange(ranges, frame.At, cursor, frame.State, "caller");
                }

                foreach (var frame in parts.Values.Where(p => p.Channel == 1).Concat(assistant.Values.Select(f => Legacy(f, 1))).OrderBy(f => f.At))
                {
                    var state = states.GetValueOrDefault(frame.Index)?.State ?? frame.State;
                    AppendRange(ranges, frame.At, frame.At.AddMilliseconds(frame.Count / 8.0), state, segment.OperatorAudio ? "operator" : "assistant");
                }

                if (parts.Count > 0)
                {
                    continue;
                }

                await audio.Put(
                    (segment with { PlaybackRevision = revision }).PlaybackKey(id),
                    Wave(segment.Started, caller.Values, assistant.Values),
                    ct);
                available.Add(segment.Id);
            }

            var gaps = ranges.Any(r => r.Kind is "missing" or "sent" or "cleared");
            await calls.Update(
                id,
                old => old.RecordingReady || old.Ended != call.Ended || !old.Segments.SequenceEqual(call.Segments) ||
                    old.DurableBatches.Count != call.DurableBatches.Count ||
                    call.DurableBatches.Any(pair => old.DurableBatches.GetValueOrDefault(pair.Key, -1) != pair.Value)
                    ? old
                    : old with
                {
                    Ranges = [.. ranges.OrderBy(range => range.From)],
                    Partial = (old.Partial && !old.PartialFromRecovery) || gaps,
                    PartialFromRecovery = gaps && (!old.Partial || old.PartialFromRecovery),
                    Segments = [.. old.Segments.Select(segment => available.Contains(segment.Id)
                        ? segment with
                        {
                            Available = true,
                            PlaybackRevision = streamed.GetValueOrDefault(segment.Id, revision),
                            TranscriptionStatus = segment.OperatorAudio && segment.TranscriptionStatus == null && string.IsNullOrWhiteSpace(options?.OperatorSpeechEndpoint)
                                ? "missing" : segment.TranscriptionStatus,
                        }
                        : segment with { Available = false, PlaybackRevision = null })],
                    RecordingReady = true,
                    Transcripts = transcripts.Count > 0
                        ? RestoredTranscripts(old, transcripts)
                        : old.Transcripts,
                },
                ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>PCM 本体を読み込まずにステレオ WAV の先頭を生成します。</summary>
    /// <param name="length">音声のバイト数。</param>
    /// <param name="rate">サンプリング周波数。</param>
    /// <returns>44 バイトのヘッダー。</returns>
    internal static byte[] Header(int length, int rate)
    {
        using var output = new MemoryStream(44);
        using var writer = new BinaryWriter(output, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(rate);
        writer.Write(rate * 4);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(length);
        return output.ToArray();
    }

    /// <summary>
    /// 稼働中に履歴を巡回し、途中で止まった録音の回収と期限切れデータの削除を行います。消せなかったデータは次の巡回で再試行します。
    /// </summary>
    /// <param name="stoppingToken">アプリが終了するときに巡回を止めるためのトークン。</param>
    /// <returns>バックグラウンド処理が終了するまでのタスク。</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                await foreach (var expiry in records.List<RecordingExpiry>("expiry", stoppingToken))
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

                await foreach (var record in calls.Candidates("IS_NULL(c.data.ended) OR NOT c.data.recordingReady", stoppingToken))
                {
                    if (record.Ended is null && record.Twilio == null && record.Ntt is not { Generation.Length: > 0 } && now - record.Updated > (record.Status is "transferring" or "web_connected" or "human_connected" ? TimeSpan.FromHours(4) : TimeSpan.FromMinutes(2)))
                    {
                        await calls.Update(
                            record.Id,
                            old => old.Updated != record.Updated ? old : old with
                            {
                                Status = "interrupted",
                                Ended = old.Updated,
                                Partial = true,
                                Disconnects = [.. old.Disconnects, new(old.Segments.LastOrDefault()?.Id ?? string.Empty, "app", old.Updated, "接続の終了通知を受信できませんでした。")],
                            },
                            stoppingToken);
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

    private static Transcript[] RestoredTranscripts(CallRecord call, List<Transcript> transcripts)
    {
        var completed = call.Segments.Where(s => s.OperatorAudio && s.TranscriptionStatus == "completed")
            .Select(s => s.Id).ToHashSet();
        var offline = call.Transcripts.Where(t => completed.Contains(t.Segment));
        return RecordingWriter.Merge([], [.. transcripts.Where(t => !completed.Contains(t.Segment)).Concat(offline).OrderBy(t => t.At)]);
    }

    private static byte[] Stereo(byte[] sound, int rate)
    {
        var result = new byte[44 + sound.Length];
        Header(sound.Length, rate).CopyTo(result, 0);
        sound.CopyTo(result, 44);
        return result;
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

    private async Task<byte[]?> LegacyWave(CallRecord call, AudioSegment segment, Dictionary<int, int> chunks, List<TimeRange> ranges, CancellationToken ct)
    {
        var count = chunks.Keys.DefaultIfEmpty(-1).Max() + 1;
        var complete = chunks.GetValueOrDefault(count - 1) == -1;
        if (chunks.GetValueOrDefault(count - 1) < 0)
        {
            count--;
        }

        var end = segment.Ended ?? call.Ended!.Value;
        using var pcm = new MemoryStream();
        var captured = false;
        for (var i = 0; i < count; i++)
        {
            var start = segment.Started.AddSeconds(i * 5);
            var marker = chunks.GetValueOrDefault(i);
            var name = RecordingWave.ChunkName(call, segment, i);
            var bytes = marker > 0 ? await audio.Get($"{call.Id}/{segment.Id}/{name}.pcm", ct) : null;
            if (bytes == null)
            {
                ranges.Add(new(start, start.AddSeconds(5), "missing", "operator"));
                pcm.Write(new byte[320000]);
                continue;
            }

            captured = true;
            pcm.Write(bytes);
            var until = start.AddSeconds(bytes.Length / 64000.0);
            ranges.Add(new(start, until, "received", "caller"));
            ranges.Add(new(start, until, "received", "operator"));
            if (i < count - 1 && bytes.Length < 320000)
            {
                ranges.Add(new(until, start.AddSeconds(5), "missing", "operator"));
                pcm.Write(new byte[320000 - bytes.Length]);
            }
        }

        var cursor = segment.Started.AddSeconds(pcm.Length / 64000.0);
        if (!captured || !complete || end > cursor.AddSeconds(2))
        {
            ranges.Add(new(cursor, end > cursor ? end : cursor, "missing", "operator"));
        }

        return captured ? Stereo(pcm.ToArray(), 16000) : null;
    }
}
