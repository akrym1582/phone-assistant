using System.Globalization;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>ブラウザー録音の要求位置に対応する断片だけを読み、WAV として配信します。</summary>
internal sealed class BrowserWave : Stream
{
    /// <summary>保存済み WAV の版と区別する接頭辞。</summary>
    internal const string Prefix = "opus-";
    private const int Block = 320000;
    private readonly IAudioStore audio;
    private readonly string folder;
    private readonly Dictionary<int, int> chunks;
    private readonly byte[] header;
    private int cached = -1;
    private byte[]? pcm;

    private BrowserWave(IAudioStore audio, CallRecord call, AudioSegment segment)
    {
        this.audio = audio;
        folder = $"{call.Id}/{segment.Id}";
        chunks = Chunks(call, segment);
        var length = Size(chunks);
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
            if (marker > 0)
            {
                var opus = marker > BrowserOpus.Marker;
                var extension = opus ? "opusbin" : "pcm";
                var bytes = await audio.Get($"{folder}/{index}.{extension}", cancellationToken)
                    ?? throw new InvalidDataException("録音断片が見つかりません。");
                decoded = opus ? BrowserOpus.Decode(bytes, marker - BrowserOpus.Marker) : bytes;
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
        if (segment.PlaybackRevision?.StartsWith(Prefix, StringComparison.Ordinal) == true)
        {
            return new BrowserWave(audio, call, segment);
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
        return call.DurableBatches.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(pair => int.Parse(pair.Key[prefix.Length..], CultureInfo.InvariantCulture), pair => pair.Value);
    }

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

    private static int Bytes(int marker) => marker > BrowserOpus.Marker ? (marker - BrowserOpus.Marker) * 4 : Math.Max(0, marker);
}
