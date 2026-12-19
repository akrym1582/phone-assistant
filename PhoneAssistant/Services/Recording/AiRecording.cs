using System.Text.Json;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>発信者の到着時刻と AI の再生予定時刻を圧縮音声とは独立して保持します。</summary>
internal static class AiRecording
{
    /// <summary>ブラウザーの固定間隔と異なる AI 区間の再生索引を識別します。</summary>
    internal const string Prefix = "ai-opus-";
    private const int Limit = 40000;

    /// <summary>時刻を保持したまま左右を別々に詰めて圧縮し、断片が揃ってから索引を保存します。</summary>
    /// <param name="audio">録音ストア。</param>
    /// <param name="folder">通話と区間の保存先。</param>
    /// <param name="batch">再試行時にも変わらない連番。</param>
    /// <param name="events">今回の保存対象。</param>
    /// <param name="ct">保存中止の通知。</param>
    /// <returns>索引の確定までの処理。</returns>
    internal static async Task Save(IAudioStore audio, string folder, int batch, List<RecordingWriter.CaptureEvent> events, CancellationToken ct)
    {
        List<Part> parts = [];
        using var left = new MemoryStream();
        using var right = new MemoryStream();
        foreach (var item in events)
        {
            if (item.Frame is not { Bytes.Length: > 0 } frame || item.Track is not ("caller" or "assistant"))
            {
                continue;
            }

            var channel = item.Track == "caller" ? 0 : 1;
            var track = channel == 0 ? left : right;
            parts.Add(new(batch, channel, (int)track.Length, frame.Index, frame.At, frame.Bytes.Length, frame.State));
            track.Write(frame.Bytes);
        }

        if (parts.Count == 0)
        {
            return;
        }

        var key = $"{folder}/{batch:D8}";
        for (var offset = 0; offset < Math.Max(left.Length, right.Length); offset += Limit)
        {
            ct.ThrowIfCancellationRequested();
            var encoded = RecordingOpus.Encode(Slice(left, offset), Slice(right, offset));
            await RecordingOpus.Save(audio, $"{key}-{offset / Limit}", encoded, ct);
        }

        await audio.Put(key + "-frames.json", JsonSerializer.SerializeToUtf8Bytes(parts, DataJson.Options), ct);

        static ReadOnlySpan<byte> Slice(MemoryStream track, int offset) => offset >= track.Length
            ? [] : track.GetBuffer().AsSpan(offset, Math.Min(Limit, (int)track.Length - offset));
    }

    /// <summary>音声を読み込まずに再生位置と保存位置を対応付けます。</summary>
    /// <param name="start">区間の開始時刻。</param>
    /// <param name="parts">重複を除いた音声の位置。</param>
    /// <returns>16 kHz 換算の再生索引。</returns>
    internal static SliceInfo[] Map(DateTimeOffset start, IEnumerable<Part> parts)
    {
        List<SliceInfo> map = [];
        foreach (var part in parts.OrderBy(p => p.Channel).ThenBy(p => p.At))
        {
            var target = Math.Max(0, (int)Math.Round((part.At - start).TotalMilliseconds * 8));
            for (var i = 0; i < part.Count;)
            {
                var source = part.Offset + i;
                var length = Math.Min(part.Count - i, Limit - (source % Limit));
                var key = $"{part.Batch:D8}-{source / Limit}";
                var slice = new SliceInfo(key, part.Channel, (source % Limit) * 2, (target + i) * 2, length * 2);
                if (map.Count > 0 && map[^1] is var last && last.Key == key && last.Channel == part.Channel &&
                    last.Target + last.Count == slice.Target && last.Source + last.Count == slice.Source)
                {
                    map[^1] = last with { Count = last.Count + slice.Count };
                }
                else
                {
                    map.Add(slice);
                }

                i += length;
            }
        }

        return [.. map];
    }

    /// <summary>録音の元フレームを照合するための位置と状態。長さと位置は 8 kHz 単位です。</summary>
    internal sealed record Part(int Batch, int Channel, int Offset, long Index, DateTimeOffset At, int Count, string State);

    /// <summary>16 kHz 換算の断片内位置と再生先。旧 JSON の場合だけ配列内のフレーム位置も保持します。</summary>
    internal sealed record SliceInfo(string Key, int Channel, int Source, int Target, int Count, int? LegacyFrame = null);
}
