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

    /// <summary>再復元後も 32 kbps の断片から左右を別時刻に再生し、ブロックをまたいでシークできます。</summary>
    /// <returns>録音の保存と復元の検証。</returns>
    [Fact]
    public async Task AiOpusPreservesChannelTimingAfterRecovery()
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var ct = TestContext.Token;
        var calls = new Calls(store, new PhoneOptions { BlobEndpoint = "https://blob.test" });
        var call = await calls.Start(Id, "anonymous", Publication.Initial, ct);
        var start = call.Started;
        var writer = new RecordingWriter(calls, store, store, NullLogger<RecordingWriter>.Instance);
        var capture = writer.Begin(call, "ai", 5);
        var tone = new byte[40000];
        for (var i = 0; i < tone.Length; i++)
        {
            AudioCodec.Encode(tone.AsSpan(i), Codec.Pcmu, (short)(12000 * Math.Sin(2 * Math.PI * 440 * i / 8000)));
        }

        capture.Audio("caller", new(0, start, tone, "received"));
        capture.Audio("assistant", new(3, start.AddSeconds(1), tone, "sent"));
        capture.Audio("playback", new(3, start, [], "cleared"));
        capture.Complete();
        await capture.Completion.WaitAsync(ct);
        var bytes = await store.Get(Id + "/ai/00000000-0.opusbin", ct);
        Assert.NotNull(bytes);
        Assert.Equal(20084, bytes.Length);
        var end = start.AddSeconds(6);
        await calls.Update(Id, c => c with { Ended = end, Segments = [new("ai", start, end)] }, ct);
        using var worker = new RecordingRecovery(calls, store, store, NullLogger<RecordingRecovery>.Instance);
        await worker.Recover(Id, ct);
        await calls.Update(Id, c => c with { RecordingReady = false }, ct);
        await worker.Recover(Id, ct);
        var saved = (await calls.Get(Id, ct))!;
        Assert.Contains(saved.Ranges, r => r.Kind == "cleared" && r.Track == "assistant");
        var segment = Assert.Single(saved.Segments);
        Assert.True(segment.Available);
        Assert.Null(await store.Get(segment.PlaybackKey(Id), ct));
        await using var wav = await RecordingWave.Open(store, saved, segment, ct);
        Assert.NotNull(wav);
        Assert.Equal(44 + (6 * 64000), wav.Length);
        var buffer = new byte[6400];
        wav.Seek(44 + 6400, SeekOrigin.Begin);
        await wav.ReadExactlyAsync(buffer, ct);
        Assert.True(Peak(0) > 1000);
        Assert.Equal(0, Peak(1));
        wav.Seek(-6400, SeekOrigin.End);
        await wav.ReadExactlyAsync(buffer, ct);
        Assert.Equal(0, Peak(0));
        Assert.True(Peak(1) > 1000);

        wav.Position = 0;
        using var output = new MemoryStream();
        await RecordingDownload.Write(wav, output, ct);
        var opus = output.ToArray();
        Assert.Equal(new byte[] { 1, 2, 0, 0, 1 }, opus[46..51]);
        var skip = BitConverter.ToUInt16(opus, 38);
        var last = opus.AsSpan().LastIndexOf("OggS"u8);
        Assert.Equal(4, opus[last + 5]);
        Assert.Equal(6 * 48000L, BitConverter.ToInt64(opus, last + 6) - skip);

        int Peak(int side) => Enumerable.Range(0, 1600).Max(i => Math.Abs((int)BitConverter.ToInt16(buffer, (i * 4) + (side * 2))));
    }

    /// <summary>更新をまたぐ録音で旧 JSON の発信者と新しい AI 音声を同じ時間軸に残します。</summary>
    /// <returns>左右の配置と再生時間を確かめるタスク。</returns>
    [Fact]
    public async Task MixedAiBatchesPreserveLegacyFrames()
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var ct = TestContext.Token;
        var calls = new Calls(store, new PhoneOptions { BlobEndpoint = "https://blob.test" });
        var call = await calls.Start(Id, "anonymous", Publication.Initial, ct);
        var start = call.Started;
        var end = start.AddMilliseconds(40);
        await Write(store, "caller", 0, [new(0, start, new byte[160], "received")]);
        await AiRecording.Save(store, $"{Id}/segment", 1, [new("assistant", new(1, start.AddMilliseconds(20), new byte[160], "sent"), null)], ct);
        await calls.Update(Id, c => c with { Ended = end, Segments = [new("segment", start, end)] }, ct);
        using var worker = new RecordingRecovery(calls, store, store, NullLogger<RecordingRecovery>.Instance);
        await worker.Recover(Id, ct);
        var saved = (await calls.Get(Id, ct))!;
        await using var stream = await RecordingWave.Open(store, saved, Assert.Single(saved.Segments), ct);
        Assert.NotNull(stream);
        Assert.Equal(44 + (640 * 4), stream.Length);
        stream.Position = 44;
        var samples = new byte[640 * 4];
        await stream.ReadExactlyAsync(samples, ct);
        Assert.Equal(AudioCodec.Decode([0], Codec.Pcmu), BitConverter.ToInt16(samples));
        Assert.Equal(0, BitConverter.ToInt16(samples, 2));
        Assert.Equal(0, BitConverter.ToInt16(samples, 320 * 4));
        Assert.Contains(Enumerable.Range(320, 320), i => BitConverter.ToInt16(samples, (i * 4) + 2) != 0);
    }

    /// <summary>Speech 未設定時の文字起こしの欠落を、録音の欠落や処理待ちと区別します。</summary>
    /// <param name="endpoint">担当者の文字起こしの接続先。</param>
    /// <param name="expected">復元後の処理状態。</param>
    /// <returns>録音と履歴の照合。</returns>
    [Theory]
    [InlineData("", "missing")]
    [InlineData("  ", "missing")]
    [InlineData("https://example.cognitiveservices.azure.com/", null)]
    public async Task MissingSpeechKeepsBrowserAudio(string endpoint, string? expected)
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var calls = new Calls(store, new PhoneOptions { BlobEndpoint = "https://blob.test" });
        var ct = TestContext.Token;
        var start = (await calls.Start(Id, "anonymous", Publication.Initial, ct)).Started;
        var end = start.AddMilliseconds(20);
        var segment = new AudioSegment("web", start, end, OperatorAudio: true);
        var transfer = new Transfer("web", "d", "t", "sales", "営業", string.Empty, "相談", start, "completed", end, start) { WebIdentity = "optest" };
        await calls.Update(
            Id,
            old => old with
            {
                Record = true,
                Ended = end,
                Segments = [segment],
                Transfers = [transfer],
                DurableBatches = new() { ["web-web-0"] = 1280, ["web-web-1"] = -1 },
            },
            ct);
        await store.Put($"{Id}/web/0.pcm", new byte[1280], ct);
        var options = new PhoneOptions { OperatorSpeechEndpoint = endpoint };
        using var worker = new RecordingRecovery(calls, store, store, NullLogger<RecordingRecovery>.Instance, options);
        await worker.Recover(Id, ct);
        var saved = (await calls.Get(Id, ct))!;
        Assert.False(saved.Partial);
        var restored = Assert.Single(saved.Segments);
        Assert.True(restored.Available);
        Assert.Equal(expected, restored.TranscriptionStatus);
    }

    /// <summary>未着の録音が揃えば部分録音の表示を解消し、通話中の欠落があれば残します。</summary>
    /// <param name="dropped">通話中に復元できない欠落が発生したかどうか。</param>
    /// <returns>遅延した音声の復元前後を照合するタスク。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateAudioOnlyClearsRecoverableGaps(bool dropped)
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var calls = new Calls(store, new PhoneOptions { BlobEndpoint = "https://blob.test" });
        var ct = TestContext.Token;
        var start = (await calls.Start(Id, "anonymous", Publication.Initial, ct)).Started;
        var end = start.AddMilliseconds(20);
        await calls.Update(
            Id,
            old => old with
            {
                Record = true,
                Ended = end,
                Partial = dropped,
                Segments = [new("web", start, end, OperatorAudio: true)],
                Transfers = [new("web", "d", "t", "sales", "営業", string.Empty, "相談", start, "completed", end, start) { WebIdentity = "optest" }],
                DurableBatches = new() { ["web-web-1"] = -1 },
            },
            ct);
        using var worker = new RecordingRecovery(calls, store, store, NullLogger<RecordingRecovery>.Instance);
        await worker.Recover(Id, ct);
        Assert.True((await calls.Get(Id, ct))!.Partial);
        await store.Put($"{Id}/web/0.pcm", new byte[1280], ct);
        await calls.Update(Id, old => old with { RecordingReady = false, DurableBatches = new(old.DurableBatches) { ["web-web-0"] = 1280 } }, ct);
        await worker.Recover(Id, ct);
        Assert.Equal(dropped, (await calls.Get(Id, ct))!.Partial);
    }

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
        var calls = new Calls(store, new PhoneOptions { BlobEndpoint = "https://blob.test" });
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
        var playback = Assert.Single(result.Segments).PlaybackKey(Id);
        var before = await store.Get(playback, TestContext.Token);
        await worker.Recover(Id, TestContext.Token);
        Assert.Equal(before, await store.Get(playback, TestContext.Token));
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
        var calls = new Calls(store, new PhoneOptions { BlobEndpoint = "https://blob.test" });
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

        Assert.Equal(3, keys.Count);
        Assert.Contains(Id + "/segment/00000000-0.opusbin", keys);
        Assert.DoesNotContain(keys, key => key.EndsWith("-caller.json", StringComparison.Ordinal));
    }

    /// <summary>
    /// 復元の開始時に未保存だったチャンクが後から確定した場合、再処理で再生ファイルを公開できることを確認します。
    /// </summary>
    /// <returns>遅延保存と二回目の復元結果を検証するタスク。</returns>
    [Fact]
    public async Task DurableChunkArrivingAfterFirstRecoveryIsEventuallyPlayable()
    {
        using var test = new TestFiles();
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = time.Token;
        var store = test.Repository;
        var audio = new BlockedAudio(store, "-frames.json");
        var calls = new Calls(store, new PhoneOptions { BlobEndpoint = "https://blob.test" });
        const string id = "CA00000000000000000000000000000003";
        const string segment = "segment";
        var call = await calls.Start(id, "+819012345678", Publication.Initial, ct);
        var writer = new RecordingWriter(calls, store, audio, NullLogger<RecordingWriter>.Instance);
        using var recovery = new RecordingRecovery(calls, store, audio, NullLogger<RecordingRecovery>.Instance);
        var capture = writer.Begin(call, segment, 1);
        capture.Audio("caller", new(0, call.Started, new byte[160], "received"));
        capture.Complete();
        await audio.Entered.Task.WaitAsync(ct);

        // 保存完了待ちを打ち切った時点で、通話の終了は先に記録されます。
        var ended = call.Started.AddMilliseconds(20);
        await calls.Update(id, old => old with { Ended = ended, Segments = [new(segment, call.Started, ended)] }, ct);
        await recovery.Recover(id, ct);
        audio.Release.TrySetResult();
        await capture.Completion.WaitAsync(ct);

        Assert.NotNull(await store.Get(id + "/segment/00000000-frames.json", ct));
        Assert.False((await calls.Get(id, ct))!.RecordingReady);
        await recovery.Recover(id, ct);
        var recovered = (await calls.Get(id, ct))!;
        Assert.True(recovered.RecordingReady);
        var interval = Assert.Single(recovered.Segments);
        Assert.True(interval.Available);
        Assert.Null(await store.Get(interval.PlaybackKey(id), ct));
        await using var stream = await RecordingWave.Open(store, recovered, interval, ct);
        Assert.NotNull(stream);
        Assert.Equal(44 + (320 * 4), stream.Length);
    }

    /// <summary>
    /// WAV の書き込み中に新しいチャンクが確定した場合、古い復元結果が履歴に公開されないことを確認します。
    /// </summary>
    /// <returns>並行する保存と復元の公開順を検証するタスク。</returns>
    [Fact]
    public async Task RecoveryDoesNotPublishAWavFromAnOutdatedBatch()
    {
        using var files = new TestFiles();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var store = files.Repository;
        var audio = new BlockedAudio(store, ".wav");
        var calls = new Calls(store, new PhoneOptions { BlobEndpoint = "https://blob.test" });
        var call = await calls.Start(Id, "+819012345678", Publication.Initial, ct);
        var start = call.Started;
        var ended = start.AddMilliseconds(40);
        await Write(store, "caller", 0, [new(0, start, new byte[160], "received")]);
        var finished = await calls.Update(
            Id,
            old => old with { Ended = ended, Segments = [new("segment", start, ended)], DurableBatches = new() { ["segment"] = 0 } },
            ct);
        using var recovery = new RecordingRecovery(calls, store, audio, NullLogger<RecordingRecovery>.Instance);
        var first = recovery.Recover(Id, ct);
        await audio.Entered.Task.WaitAsync(ct);

        // 先頭のチャンクを含む WAV が保存される前に、末尾のチャンクを確定させます。
        await Write(store, "caller", 1, [new(1, start.AddMilliseconds(20), new byte[160], "received")]);
        await calls.Update(Id, old => old with { DurableBatches = new() { ["segment"] = 1 } }, ct);
        audio.Release.SetResult();
        await first;
        var afterRace = (await calls.Get(Id, ct))!;
        Assert.False(afterRace.RecordingReady);
        Assert.Equal(finished.Segments, afterRace.Segments);

        await recovery.Recover(Id, ct);
        var recovered = (await calls.Get(Id, ct))!;
        Assert.True(recovered.RecordingReady);
        var interval = Assert.Single(recovered.Segments);
        Assert.True(interval.Available);
        Assert.Equal(44 + (320 * 4), (await store.Get(interval.PlaybackKey(Id), ct))!.Length);
    }

    /// <summary>保存先または録音許可がない場合は案内と音声を省略し、発話だけを保存します。</summary>
    /// <param name="endpoint">Blob の接続先。</param>
    /// <param name="container">コンテナー名。</param>
    /// <param name="enabled">公開版の録音設定。</param>
    /// <returns>端末内のテスト用保存先に残ったデータを確認するタスク。</returns>
    [Theory]
    [InlineData("", "recordings", true)]
    [InlineData("   ", "recordings", true)]
    [InlineData("https://blob.test", "", true)]
    [InlineData("https://blob.test", "recordings", false)]
    public async Task OnlyTranscriptsWithoutRecording(string endpoint, string container, bool enabled)
    {
        using var files = new TestFiles();
        var ct = TestContext.Token;
        var store = files.Repository;
        var options = new PhoneOptions { BlobEndpoint = endpoint, BlobContainer = container };
        var calls = new Calls(store, options);
        Assert.True(Publication.Initial.Settings.Record);
        var publication = Publication.Initial with { Settings = Publication.Initial.Settings with { Record = enabled } };
        var call = await calls.Start(Id, "anonymous", publication, ct);
        Assert.False(call.Record);
        Assert.DoesNotContain("録音", Reception.Notice(publication.Settings, call.Record, true));
        var writer = new RecordingWriter(calls, store, store, NullLogger<RecordingWriter>.Instance);
        var capture = writer.Begin(call, "segment", 1);
        capture.Audio("caller", new(0, call.Started, new byte[160], "received"));
        capture.Transcript(new("ai", "caller", call.Started, call.Started, "伝言"));
        capture.Complete();
        await capture.Completion.WaitAsync(ct);
        Assert.EndsWith("-transcripts.json", await store.List(Id + "/segment/", ct).SingleAsync(ct));
        Assert.Equal("伝言", Assert.Single((await calls.Get(Id, ct))!.Transcripts).Text);
    }

    /// <summary>途中からの再生では要求外の断片を読まず、欠落部分の無音と後続の位置を維持します。</summary>
    /// <returns>シーク後に読み取った音声の確認。</returns>
    [Fact]
    public async Task OpusSeekSkipsEarlierBlobs()
    {
        using var files = new TestFiles();
        var ct = TestContext.Token;
        var segment = new AudioSegment("web", DateTimeOffset.UtcNow, PlaybackRevision: RecordingWave.Prefix + "test");
        var call = new CallRecord(Id, "anonymous", segment.Started, "initial", "initial")
        {
            DurableBatches = new() { ["web-web-0"] = RecordingOpus.Marker + 80000, ["web-web-2"] = RecordingOpus.Marker + 3200, ["web-web-3"] = -1 },
        };
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "stereo-tones.opusbin"), ct);
        await files.Repository.Put($"{Id}/web/2.opusbin", bytes, ct);
        await using var stream = await RecordingWave.Open(files.Repository, call, segment, ct);
        Assert.NotNull(stream);
        Assert.Equal(44 + 640000 + 12800, stream.Length);
        stream.Seek(-12804, SeekOrigin.End);
        var tail = new byte[12804];
        await stream.ReadExactlyAsync(tail, ct);
        Assert.Equal(new byte[4], tail[..4]);
        Assert.Equal(RecordingOpus.Decode(bytes, 3200), tail[4..]);
    }

    private static Task Write(IAudioStore store, string track, int index, AudioFrame[] frames) =>
        store.Put(
            $"{Id}/segment/{index:D8}-{track}.json",
            JsonSerializer.SerializeToUtf8Bytes(new AudioChunk("segment", track, index, frames), DataJson.Options),
            TestContext.Token);

    private sealed class BlockedAudio(IAudioStore inner, string suffix) : IAudioStore
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task Put(string key, byte[] data, CancellationToken ct)
        {
            if (key.EndsWith(suffix, StringComparison.Ordinal) && Entered.TrySetResult())
            {
                await Release.Task.WaitAsync(ct);
            }

            await inner.Put(key, data, ct);
        }

        public Task<byte[]?> Get(string key, CancellationToken ct) => inner.Get(key, ct);

        public IAsyncEnumerable<string> List(string prefix, CancellationToken ct) => inner.List(prefix, ct);

        public Task Delete(string key, CancellationToken ct) => inner.Delete(key, ct);
    }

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
