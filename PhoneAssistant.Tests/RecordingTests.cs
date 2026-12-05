using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>
/// 保存済みの断片を使って録音を安全に復元できることを検証します。正常時だけでなく、保存の失敗と疎なチャンクも再現します。
/// </summary>
public sealed class RecordingTests
{
    private const string Id = "CA00000000000000000000000000000002";

    /// <summary>
    /// 発信者側の欠落と AI 側の再生確認が区別され、復元を再度実行しても WAV の長さや内容が変わらないことを確認します。
    /// </summary>
    /// <param name="mark">AI 音声の再生確認が示す最終状態。</param>
    /// <param name="gap">発信者側に欠落した音声があるかどうか。</param>
    /// <param name="partial">管理画面で部分録音を示すべきかどうか。</param>
    /// <returns>録音の復元結果を検証するテストのタスク。</returns>
    [Theory]
    [InlineData("played", false, false)]
    [InlineData("sent", false, true)]
    [InlineData("cleared", false, true)]
    [InlineData("played", true, true)]
    public async Task RecoveryKeepsMarksGapsAndStablePlayback(string mark, bool gap, bool partial)
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var calls = new Calls(store);
        var call = await calls.Start(Id, "+819012345678", Publication.Initial, TestContext.Token);
        var start = call.Started;
        var segment = new AudioSegment("segment", start, start.AddMilliseconds(40));
        await calls.Update(Id, current => current with { Ended = segment.Ended, Segments = [segment] }, TestContext.Token);
        using var worker = new RecordingRecovery(calls, store, store, NullLogger<RecordingRecovery>.Instance);
        var caller = new AudioFrame(0, start, new byte[160], "received");
        await Write(store, "caller", 0, [caller, caller, new(1, start.AddMilliseconds(20), FrameBuffer.Silence, gap ? "missing" : "received")]);
        await Write(store, "assistant", 0, [new(5, start, new byte[160], "sent")]);
        if (mark != "sent")
        {
            await Write(store, "playback", 1, [new(5, start, [], mark)]);
        }

        await worker.Recover(Id, TestContext.Token);
        var result = (await calls.Get(Id, TestContext.Token))!;
        Assert.True(result.RecordingReady);
        Assert.True(Assert.Single(result.Segments).Available);
        Assert.Equal(partial, result.Partial);
        Assert.Contains(result.Ranges, r => r.Track == "assistant" && r.Kind == mark);
        Assert.Equal(gap, result.Ranges.Any(r => r.Kind == "missing"));
        var before = await store.Get(Id + "/segment/playback.wav", TestContext.Token);
        await worker.Recover(Id, TestContext.Token);
        Assert.Equal(before, await store.Get(Id + "/segment/playback.wav", TestContext.Token));
        Assert.Equal(44 + (320 * 4), before!.Length);
    }

    /// <summary>
    /// 音声を保存した後で文字起こしの保存に失敗しても、再試行時に同じ発話を二度登録しないことを確認します。
    /// </summary>
    /// <param name="failOnce">文字起こしの初回保存に失敗を注入するかどうか。</param>
    /// <returns>保存と保存回数を検証するテストのタスク。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordingBatchesRetryWithoutDuplicatingSpeech(bool failOnce)
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var calls = new Calls(store);
        var call = await calls.Start(Id, "+819012345678", Publication.Initial, TestContext.Token);
        var flaky = new FlakyAudio(store, failOnce);
        var writer = new RecordingWriter(calls, store, flaky, NullLogger<RecordingWriter>.Instance);
        var capture = writer.Begin(call, "segment", 1);
        capture.Audio("caller", new(0, call.Started, new byte[160], "received"));
        capture.Transcript(new("ai", "caller", call.Started, call.Started, "テスト"));
        capture.Complete();
        await capture.Completion.WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal(failOnce, flaky.Failed);
        Assert.Equal("テスト", Assert.Single((await calls.Get(Id, TestContext.Token))!.Transcripts).Text);
        List<string> keys = [];
        await foreach (var key in store.List(Id + "/segment/", TestContext.Token))
        {
            keys.Add(key);
        }

        Assert.Equal(2, keys.Count);
    }

    private static Task Write(IAudioStore store, string track, int index, AudioFrame[] frames) =>
        store.Put(
            $"{Id}/segment/{index:D8}-{track}.json",
            JsonSerializer.SerializeToUtf8Bytes(new AudioChunk("segment", track, index, frames), DataJson.Options),
            TestContext.Token);

    private sealed class FlakyAudio(IAudioStore inner, bool failOnce) : IAudioStore
    {
        public bool Failed { get; private set; }

        public Task Put(string key, byte[] data, CancellationToken ct)
        {
            if (failOnce && !Failed && key.EndsWith("-transcripts.json", StringComparison.Ordinal))
            {
                Failed = true;
                throw new IOException("Simulated storage error after the audio chunk is committed.");
            }

            return inner.Put(key, data, ct);
        }

        public Task<byte[]?> Get(string key, CancellationToken ct) => inner.Get(key, ct);

        public IAsyncEnumerable<string> List(string prefix, CancellationToken ct) => inner.List(prefix, ct);

        public Task Delete(string key, CancellationToken ct) => inner.Delete(key, ct);
    }
}
