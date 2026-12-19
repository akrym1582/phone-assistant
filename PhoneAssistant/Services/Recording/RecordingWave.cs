using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>AI と担当者録音の要求位置に対応する断片だけを読み、WAV として配信します。</summary>
internal sealed class RecordingWave : Stream
{
    /// <summary>保存済み WAV の版と区別する接頭辞。</summary>
    internal const string Prefix = "opus-";
    private const int Block = 320000;
    private readonly IAudioStore audio;
    private readonly string folder;
    private readonly Dictionary<int, int> chunks;
    private readonly Dictionary<int, string> names;
    private readonly byte[] header;
    private readonly AiRecording.SliceInfo[]? map;
    private int cached = -1;
    private byte[]? pcm;

    private RecordingWave(IAudioStore audio, CallRecord call, AudioSegment segment, AiRecording.SliceInfo[]? map = null)
    {
        this.audio = audio;
        folder = $"{call.Id}/{segment.Id}";
        chunks = Chunks(call, segment);
        names = chunks.Keys.ToDictionary(i => i, i => ChunkName(call, segment, i));
        this.map = map;
        var length = map == null ? Size(chunks) : checked(map.Max(s => s.Target + s.Count) * 4);
        header = RecordingRecovery.Header(length, 16000);
        Length = header.Length + length;
    }

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    public override bool CanSeek => true;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length { get; }

    /// <inheritdoc/>
    public override long Position { get; set; }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin)
    {
        var basis = origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => Position,
            SeekOrigin.End => Length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        var next = checked(basis + offset);
        ArgumentOutOfRangeException.ThrowIfNegative(next);
        return Position = next;
    }

    /// <inheritdoc/>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc/>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Position >= Length || buffer.IsEmpty)
        {
            return 0;
        }

        if (Position < header.Length)
        {
            var slice = header.AsMemory((int)Position);
            var take = Math.Min(slice.Length, buffer.Length);
            slice[..take].CopyTo(buffer);
            Position += take;
            return take;
        }

        var at = (int)Position - header.Length;
        var index = at / Block;
        var offset = at % Block;
        if (index != cached)
        {
            var marker = chunks.GetValueOrDefault(index);
            byte[]? decoded = null;
            if (map != null)
            {
                decoded = await ReadAiBlock(index, map, cancellationToken);
            }
            else if (marker > 0)
            {
                var opus = marker > RecordingOpus.Marker;
                var extension = opus ? "opusbin" : "pcm";
                var bytes = await audio.Get($"{folder}/{names[index]}.{extension}", cancellationToken)
                    ?? throw new InvalidDataException("録音断片が見つかりません。");
                decoded = opus ? RecordingOpus.Decode(bytes, marker - RecordingOpus.Marker) : bytes;
                if (decoded?.Length != Bytes(marker))
                {
                    throw new InvalidDataException("録音断片を復号できません。");
                }
            }

            pcm = decoded;
            cached = index;
        }

        var size = Math.Min(buffer.Length, Math.Min(Block - offset, (int)(Length - Position)));
        buffer.Span[..size].Clear();
        if (pcm != null && offset < pcm.Length)
        {
            pcm.AsMemory(offset, Math.Min(pcm.Length - offset, size)).CopyTo(buffer);
        }

        Position += size;
        return size;
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Flush()
    {
    }

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>版に応じてオンデマンド復号または従来の保存済み WAV を開きます。</summary>
    /// <param name="audio">非公開の録音ストア。</param>
    /// <param name="call">権限と期限を確認済みの通話。</param>
    /// <param name="segment">対象区間。</param>
    /// <param name="ct">読み込み中止の通知。</param>
    /// <returns>配信用の読み取りストリーム。旧 WAV がなければ空。</returns>
    internal static async Task<Stream?> Open(IAudioStore audio, CallRecord call, AudioSegment segment, CancellationToken ct)
    {
        if (segment.PlaybackRevision?.StartsWith(AiRecording.Prefix, StringComparison.Ordinal) == true)
        {
            var json = await audio.Get($"{call.Id}/{segment.Id}/map-{segment.PlaybackRevision}.json", ct);
            return json == null ? null : new RecordingWave(audio, call, segment, JsonSerializer.Deserialize<AiRecording.SliceInfo[]>(json, DataJson.Options)!);
        }

        if (segment.PlaybackRevision?.StartsWith(Prefix, StringComparison.Ordinal) == true)
        {
            return new RecordingWave(audio, call, segment);
        }

        return await audio.Get(segment.PlaybackKey(call.Id), ct) is { } bytes ? new MemoryStream(bytes, writable: false) : null;
    }

    /// <summary>転送試行に属する保存済み断片と終了印を抽出します。</summary>
    /// <param name="call">通話履歴。</param>
    /// <param name="segment">担当者区間。</param>
    /// <returns>連番と保存マーカーの対応。</returns>
    internal static Dictionary<int, int> Chunks(CallRecord call, AudioSegment segment)
    {
        var prefix = $"web-{segment.Id}-";
        var chunks = call.DurableBatches.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(pair => int.Parse(pair.Key[prefix.Length..], CultureInfo.InvariantCulture), pair => pair.Value);
        var draftPrefix = $"checkpoint-{segment.Id}-";
        foreach (var pair in call.DurableBatches.Where(p => p.Key.StartsWith(draftPrefix, StringComparison.Ordinal)))
        {
            chunks.TryAdd(int.Parse(pair.Key[draftPrefix.Length..], CultureInfo.InvariantCulture), pair.Value);
        }

        return chunks;
    }

    /// <summary>復元時の履歴が指す確定音声または途中データの名前を選びます。</summary>
    /// <param name="call">読み取り時点の履歴。</param>
    /// <param name="segment">担当者の録音区間。</param>
    /// <param name="index">5 秒単位の連番。</param>
    /// <returns>拡張子を含まないファイル名。</returns>
    internal static string ChunkName(CallRecord call, AudioSegment segment, int index) =>
        !call.DurableBatches.ContainsKey($"web-{segment.Id}-{index}") &&
        call.DurableBatches.TryGetValue($"checkpoint-{segment.Id}-{index}", out var marker)
            ? $"{index}-checkpoint-{marker}" : index.ToString(CultureInfo.InvariantCulture);

    /// <summary>音声を復号せず、確定済みのサンプル数から保存範囲と欠落を記録します。</summary>
    /// <param name="call">終了時刻を含む通話。</param>
    /// <param name="segment">担当者区間。</param>
    /// <param name="chunks">保存済み断片の情報。</param>
    /// <param name="ranges">履歴に反映する範囲。</param>
    internal static void Describe(CallRecord call, AudioSegment segment, Dictionary<int, int> chunks, List<TimeRange> ranges)
    {
        var length = Size(chunks);
        for (var offset = 0; offset < length; offset += Block)
        {
            var start = segment.Started.AddSeconds(offset / 64000.0);
            var bytes = Bytes(chunks.GetValueOrDefault(offset / Block));
            var until = start.AddSeconds(bytes / 64000.0);
            if (bytes > 0)
            {
                ranges.Add(new(start, until, "received", "caller"));
                ranges.Add(new(start, until, "received", "operator"));
            }

            if (bytes < Block && offset + Block <= length)
            {
                ranges.Add(new(until, start.AddSeconds(5), "missing", "operator"));
            }
        }

        var cursor = segment.Started.AddSeconds(length / 64000.0);
        var end = segment.Ended ?? call.Ended!.Value;
        if (chunks[chunks.Keys.Max()] != -1 || end > cursor.AddSeconds(2))
        {
            ranges.Add(new(cursor, end > cursor ? end : cursor, "missing", "operator"));
        }
    }

    private static int Size(Dictionary<int, int> chunks)
    {
        var last = chunks.Keys.Max();
        if (chunks[last] < 0)
        {
            last--;
        }

        var tail = Bytes(chunks.GetValueOrDefault(last));
        return (last * Block) + (tail == 0 ? Block : tail);
    }

    private static int Bytes(int marker) => marker > RecordingOpus.Marker ? (marker - RecordingOpus.Marker) * 4 : Math.Max(0, marker);

    private async Task<byte[]> ReadAiBlock(int index, AiRecording.SliceInfo[] slices, CancellationToken ct)
    {
        const int samples = Block / 4;
        var start = index * samples;
        var result = new byte[Block];
        foreach (var group in slices.Where(s => s.Target < start + samples && s.Target + s.Count > start).GroupBy(s => s.Key))
        {
            if (group.First().LegacyFrame != null)
            {
                var json = await audio.Get($"{folder}/{group.Key}", ct)
                    ?? throw new InvalidDataException("旧形式の録音断片が見つかりません。");
                var frames = JsonSerializer.Deserialize<AudioChunk>(json, DataJson.Options)!.Frames;
                foreach (var part in group)
                {
                    var bytes = frames[part.LegacyFrame!.Value].Bytes;
                    var from = Math.Max(start, part.Target);
                    var to = Math.Min(start + samples, part.Target + part.Count);
                    for (var i = from; i < to; i++)
                    {
                        var sample = AudioCodec.Decode(bytes.AsSpan((i - part.Target) / 2, 1), Codec.Pcmu);
                        BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(((i - start) * 4) + (part.Channel * 2)), sample);
                    }
                }

                continue;
            }

            var data = await audio.Get($"{folder}/{group.Key}.opusbin", ct)
                ?? throw new InvalidDataException("AI 録音断片が見つかりません。");
            var decoded = RecordingOpus.Decode(data, RecordingOpus.Samples(data))
                ?? throw new InvalidDataException("AI 録音断片を復号できません。");
            foreach (var part in group)
            {
                var from = Math.Max(start, part.Target);
                var to = Math.Min(start + samples, part.Target + part.Count);
                for (var i = from; i < to; i++)
                {
                    var source = ((part.Source + i - part.Target) * 4) + (part.Channel * 2);
                    var target = ((i - start) * 4) + (part.Channel * 2);
                    result[target] = decoded[source];
                    result[target + 1] = decoded[source + 1];
                }
            }
        }

        return result;
    }
}
