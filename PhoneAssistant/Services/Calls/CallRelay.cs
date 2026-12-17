using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>
/// 1 通話の 電話音声と、同じ通話中に開く AzureLive セッションを結びつけます。AI の接続だけが途切れても、発信者の回線と録音は同じ着信として扱います。
/// </summary>
/// <param name="records">介入と障害時の運用設定。</param>
/// <param name="cases">接続障害の対応先。</param>
/// <param name="providers">着信回線に応じた転送と切断の窓口。</param>
/// <param name="recovery">NTT 音声接続の世代と期限を管理します。</param>
/// <param name="twilioRecovery">Twilio の接続世代と所有期限を管理します。</param>
/// <param name="signals">復帰状態を再照合するための通知元。</param>
/// <param name="transfers">NTT の部署応答と復帰案内の処理権を照合します。</param>
/// <param name="calls">通話状態と接続区間を履歴に反映するサービス。</param>
/// <param name="settings">着信時に固定された運用設定の取得元。</param>
/// <param name="recordings">受信を止めずに音声と発話を保存する書き込み先。</param>
/// <param name="liveConnection">通話が参照する版の音声エージェントに接続する窓口。</param>
/// <param name="telephony">着信とストリームの契約を照合するサービス。</param>
/// <param name="tools">通話中のナレッジ検索と転送を扱うサービス。</param>
/// <param name="desk">ブラウザーで受話できる部署の待機者を管理する窓口。</param>
/// <param name="captions">録音が有効な担当者通話のライブ字幕を生成するサービス。</param>
/// <param name="lifetime">サーバーが停止する際に中継を片付けるための通知元。</param>
/// <param name="log">外部サービスの切断や復旧を運用者へ伝えるログ。</param>
public sealed class CallRelay(
    IRecords records, CaseService cases, CallProviders providers, TransferSignals signals, NttTransfers transfers, NttRecovery recovery, TwilioRecovery twilioRecovery,
    Calls calls, SettingsService settings, RecordingWriter recordings, ILiveConnection liveConnection,
    Telephony telephony, CallTools tools, OperatorDesk desk, OperatorLiveCaptions captions, IHostApplicationLifetime lifetime, ILogger<CallRelay> log)
{
    private static readonly string WaitingTone = MakeWaitingTone();

    /// <summary>
    /// 署名検証を済ませた 電話接続で音声中継を開始し、接続の終了まで通話を扱います。最後に AI セッションの終了と録音の保存を試みます。
    /// </summary>
    /// <param name="webSocket">電話事業者との WebSocket 接続。</param>
    /// <param name="request">接続要求を終了させるためのトークン。</param>
    /// <param name="ntt">NTT の接続だけで使用する認証元。省略時は Twilio。</param>
    /// <returns>中継と後片付けが終わるまでのタスク。</returns>
    public async Task Run(WebSocket webSocket, CancellationToken request, NttCpaas? ntt = null)
    {
        using var phone = new JsonSocket(webSocket);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(request, lifetime.ApplicationStopping);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(10));
        string? callId = null;
        string? segment = null;
        RecordingWriter.Capture? capture = null;
        StreamState? streamState = null;
        var stopped = false;
        DateTimeOffset ended;
        var reason = "connection_lost";
        var generation = string.Empty;
        var token = string.Empty;
        Task? maintenance = null;
        MediaLease? lease = null;
        Task? frames = null;
        Task? live = null;
        try
        {
            string id;
            string sid;
            AudioFormat inputFormat;
            NttAudio? audio = null;
            if (ntt is not null)
            {
                if (await phone.Receive(startup.Token) is not { } connected ||
                    connected.Text("event") != "websocket:connected" ||
                    connected.Text("content-type") != "audio/l16;rate=8000" ||
                    (lease = await recovery.Accept(connected, startup.Token)) == null)
                {
                    return;
                }

                id = connected.Text("historyId");
                generation = connected.Text("generation");
                maintenance = recovery.Maintain(lease, stop);
                sid = id;
                audio = new(webSocket, () =>
                {
                    if (lease.Lost is { } lost)
                    {
                        log.LogInformation("NTT bidirectional audio {Call} generation {Generation} after {Milliseconds} ms", id, lease.Generation, (DateTimeOffset.UtcNow - lost).TotalMilliseconds);
                    }
                });
                inputFormat = AudioFormat.Twilio;
            }
            else
            {
                var start = await WaitFor(phone, "start", startup.Token);
                var parameters = start.GetProperty("start");
                id = parameters.Text("callSid");
                if (!Telephony.IsCallId(id) || !telephony.Owns(parameters.Text("accountSid")))
                {
                    return;
                }

                token = parameters.GetProperty("customParameters").Text("token");
                sid = parameters.Text("streamSid");
                var format = parameters.GetProperty("mediaFormat");
                inputFormat = AudioFormat.Parse(format.Text("encoding"), format.Integer("sampleRate"), format.Integer("channels"));
            }

            var initial = await calls.Get(id, startup.Token);
            if (initial is null || initial.Ended is not null || (initial.Ntt?.Generation ?? string.Empty) != generation)
            {
                return;
            }

            if (ntt == null)
            {
                if (initial.Twilio != null)
                {
                    lease = await twilioRecovery.Accept(initial, token, startup.Token);
                    if (lease == null)
                    {
                        return;
                    }

                    generation = initial.MediaGeneration!;
                    maintenance = twilioRecovery.Maintain(lease, stop);
                }
                else if (twilioRecovery.Enabled || !telephony.CanStream(id, token))
                {
                    return;
                }
            }

            var publication = await settings.Get(initial.PublicationId, startup.Token);
            var person = publication.Settings.People.FirstOrDefault(p => p.Enabled && p.Number == initial.ForwardedFrom);
            var prompts = SettingsService.Customize(
                SettingsService.ParsePrompts(publication.Settings.PromptsYaml), person, publication.Settings.People.Length > 0);
            var provider = providers.For(id) ?? throw new InvalidOperationException();
            var livePrompts = provider.Configure(prompts, publication.Settings.Departments);

            if (person != null)
            {
                publication = publication with { AgentVersion = publication.Versions[person.Number] };
            }

            var session = new AudioSegment(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
            var current = await calls.Update(
                id,
                old => old.Ended != null || (old.MediaGeneration ?? string.Empty) != generation ||
                    old.Status != (ntt != null ? "ntt_connecting" : initial.Status == "twilio_recovering" ? "twilio_recovering" : "starting")
                    ? old : old with
                {
                    Segments = [.. old.Segments, session],
                    Status = "answering",
                    RecordingReady = false,
                },
                startup.Token);
            if (!current.Segments.Any(s => s.Id == session.Id))
            {
                return;
            }

            callId = id;
            segment = session.Id;
            capture = recordings.Begin(current, segment, publication.Settings.SegmentSeconds);
            var stream = new StreamState(phone, sid, capture, session, audio);
            streamState = stream;
            stream.Lease = lease;
            if (ntt == null && lease is { Lost: { } lostAt })
            {
                stream.Restored = () => log.LogInformation("Twilio bidirectional audio {Call} generation {Generation} after {Milliseconds} ms", id, lease.Generation, (DateTimeOffset.UtcNow - lostAt).TotalMilliseconds);
            }

            stream.Lifetime = stop.Token;
            if (ntt != null && lease is { Generation: > 1 } && current.Transfers.LastOrDefault() is { Ntt.Phase: "returning" })
            {
                stream.Conference = current.Transfers.Last().Id;
                stream.Waiting = true;
            }

            frames = Pace(stream, session.Started, new AudioRoute(inputFormat, AudioFormat.Twilio), stop.Token);
            live = RunAzureLive(id, segment, current.Transfers.LastOrDefault(), publication, livePrompts, prompts.AllowTransfer, stream, stop.Token);
            if (audio is not null)
            {
                await audio.Receive(stream.Input.Writer, stop.Token, () => stream.Conference != null);
                stopped = true;
                return;
            }

            while (true)
            {
                var next = await phone.Receive(stop.Token);
                if (next is null)
                {
                    break;
                }

                var message = next.Value;
                switch (message.Text("event"))
                {
                    case "media":
                        var media = message.GetProperty("media");
                        var timestamp = media.Integer("timestamp", -1);
                        var payload = media.Text("payload");
                        if (timestamp >= 0 && payload.Length is > 0 and <= 4096)
                        {
                            if (stream.Input.Writer.TryWrite((timestamp, payload)))
                            {
                                stream.MarkDirection(1);
                            }
                        }

                        break;
                    case "mark":
                        await stream.Acknowledge(message.GetProperty("mark").Text("name"), stop.Token);
                        break;
                    case "stop":
                        stopped = true;
                        reason = "stop";
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested || startup.IsCancellationRequested)
        {
            reason = lifetime.ApplicationStopping.IsCancellationRequested ? "app_stopping" : "cancelled";
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Phone media connection ended for {Call}", callId);
        }
        finally
        {
            ended = DateTimeOffset.UtcNow;
            await stop.CancelAsync();
            if (ntt != null && lease != null)
            {
                using var lost = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await recovery.Lost(lease.Id, generation, lost.Token);
                }
                catch (Exception e)
                {
                    log.LogWarning("NTT loss will be detected by lease expiry {Call} {Error}", lease.Id, e.GetType().Name);
                }
            }

            foreach (var task in new[] { frames, live, maintenance })
            {
                if (task is not null)
                {
                    try
                    {
                        await task;
                    }
                    catch (Exception e) when (e is OperationCanceledException or WebSocketException)
                    {
                        log.LogDebug(e, "Media task ended for {Call}", callId);
                    }
                    catch (Exception e)
                    {
                        log.LogWarning(e, "Media task failed for {Call}", callId);
                        reason = "media_error";
                    }
                }
            }

            if (streamState is not null)
            {
                capture = streamState.Capture;
                segment = streamState.Segment.Id;
                try
                {
                    await Task.WhenAll(streamState.PreviousCaptures).WaitAsync(TimeSpan.FromSeconds(8));
                }
                catch (Exception e)
                {
                    log.LogWarning(e, "A previous recording segment did not flush for {Call}", callId);
                }
            }

            if (callId is not null && segment is not null && capture is not null)
            {
                capture.Complete();
                try
                {
                    await capture.Completion.WaitAsync(TimeSpan.FromSeconds(8));
                }
                catch (TimeoutException)
                {
                    log.LogWarning("Recording flush will finish in the background for {Call}", callId);
                }

                using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await calls.Update(
                    callId,
                    old =>
                {
                    var last = old.Segments.LastOrDefault()?.Id == segment;
                    var attempt = old.Transfers.LastOrDefault();
                    var pending = last && old.Ntt?.Generation == generation && attempt?.Ntt is { Phase: not "done" };
                    var replaced = (old.MediaGeneration ?? string.Empty) != generation;
                    if (replaced)
                    {
                        return old;
                    }

                    var transferring = lease != null || ntt != null || pending || old.Status is "transferring" or "human_connected" or "starting" or "transferred";
                    var current = pending ? NttTransfers.MarkMediaEnded(old, attempt!) : old;
                    return current with
                    {
                        Segments = [.. old.Segments.Select(s => s.Id == segment ? s with { Ended = s.Ended ?? ended } : s)],
                        Disconnects = stopped ? old.Disconnects : [.. old.Disconnects, new(segment, ntt is null ? "twilio" : "ntt", ended, reason)],
                        Partial = old.Partial || !stopped || capture.Dropped,
                        Ended = last && !transferring ? old.Ended ?? ended : old.Ended,
                        Status = last && !transferring && old.Ended is null ? (stopped ? "completed" : "interrupted")
                            : last && old.Twilio != null && old.Ended == null && old.Status == "answering" ? "twilio_recovering" : old.Status,
                        RecordingReady = false,
                    };
                },
                    finish.Token);
            }

            if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "stream ended", close.Token);
                }
                catch (Exception e) when (e is WebSocketException or OperationCanceledException)
                {
                    log.LogDebug(e, "Could not acknowledge phone stream closure");
                }
            }
        }
    }

    /// <summary>音声接続の開始など指定の通知まで待ちます。</summary>
    /// <param name="socket">接続先。</param>
    /// <param name="name">待機するイベント名。</param>
    /// <param name="ct">待機期限。</param>
    /// <returns>一致した通知。</returns>
    internal static async Task<JsonElement> WaitFor(JsonSocket socket, string name, CancellationToken ct)
    {
        while (await socket.Receive(ct) is { } message)
        {
            if (message.Text("type") == name || message.Text("event") == name)
            {
                return message;
            }

            if (message.Text("type") == "error")
            {
                throw new InvalidDataException("The remote endpoint rejected the session.");
            }
        }

        throw new EndOfStreamException($"The socket closed before {name}.");
    }

    private static async Task Pace(StreamState stream, DateTimeOffset started, AudioRoute route, CancellationToken ct)
    {
        var buffer = new FrameBuffer();
        try
        {
            await Task.Delay(60, ct);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            while (await timer.WaitForNextTickAsync(ct))
            {
                ReadInput();
                var (payload, bytes) = CaptureFrame();
                if (stream.Conference != null)
                {
                    continue;
                }

                if (stream.Operator is { } operatorCall)
                {
                    operatorCall.Caller.Writer.TryWrite(bytes);
                    operatorCall.CaptionAudio?.Caller.Writer.TryWrite(bytes);
                    if (operatorCall.Microphone.Reader.TryRead(out var microphone))
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        deadline.CancelAfter(TimeSpan.FromMilliseconds(300));
                        try
                        {
                            await stream.Play(Convert.ToBase64String(microphone), deadline.Token, operatorCall);
                            operatorCall.CaptionAudio?.Operator.Writer.TryWrite(microphone);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            operatorCall.End.TrySetResult("operator-disconnected");
                        }
                    }

                    continue;
                }

                if (stream.Waiting)
                {
                    continue;
                }

                await stream.Listen(bytes, ct);
                if (stream.Live is { } found && !found.InputFrames.Writer.TryWrite(payload))
                {
                    found.Failed.TrySetResult();
                }
            }
        }
        finally
        {
            ReadInput();
            while (buffer.HasPending)
            {
                CaptureFrame();
            }
        }

        void ReadInput()
        {
            while (stream.Input.Reader.TryRead(out var entry))
            {
                buffer.Add(entry.At, entry.Payload);
            }
        }

        (string Payload, byte[] Bytes) CaptureFrame()
        {
            var frame = buffer.Take();
            var payload = frame.Payload;
            byte[] bytes;
            try
            {
                payload = frame.Missing ? payload : route.Relay(payload);
                bytes = Convert.FromBase64String(payload);
            }
            catch (Exception e) when (e is FormatException or InvalidDataException)
            {
                bytes = [];
            }

            var missing = frame.Missing || bytes.Length != 160;
            if (missing)
            {
                bytes = FrameBuffer.Silence;
                payload = Convert.ToBase64String(bytes);
            }

            var at = started.AddMilliseconds(frame.Index * 20);
            stream.RecordCaller(new(frame.Index, at, bytes, missing ? "missing" : "received"));
            return (payload, bytes);
        }
    }

    private static async Task WriteAzureLive(LiveState found, CancellationToken ct)
    {
        try
        {
            await foreach (var payload in found.InputFrames.Reader.ReadAllAsync(ct))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromMilliseconds(300));
                await found.Socket.Send(new { type = "session.input_audio.append", audio = found.Input.Relay(payload) }, deadline.Token);
            }
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException or InvalidDataException)
        {
            found.Failed.TrySetResult();
        }
    }

    private static string MakeWaitingTone()
    {
        var bytes = new byte[3200];
        for (var i = 0; i < bytes.Length; i++)
        {
            AudioCodec.Encode(bytes.AsSpan(i, 1), Codec.Pcmu, (short)(1500 * Math.Sin(2 * Math.PI * 440 * i / 8000)));
        }

        return Convert.ToBase64String(bytes);
    }

    private async Task RunAzureLive(string call, string segment, Transfer? previous, Publication publication, Prompts prompts, bool allowFallbackTransfer, StreamState stream, CancellationToken stop)
    {
        var failures = 0;
        var reconnect = false;
        while (!stop.IsCancellationRequested)
        {
            var normal = false;
            var connected = DateTimeOffset.UtcNow;
            try
            {
                var continuation = stream.Conference;
                if (continuation != null)
                {
                    var handoff = await signals.WaitForReturn(calls, call, continuation, stream.Segment.Id, stream.Generation, stop);
                    if (handoff == null)
                    {
                        return;
                    }

                    previous = handoff;
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var sessionPrompts = prompts;
                if (stream.Lease != null && (reconnect || stream.Lease.Generation > 1 || (Telephony.IsCallId(call) && previous != null)))
                {
                    var latest = await calls.Get(call, timeout.Token);
                    if (latest == null || latest.Ended != null || latest.Status != "answering" ||
                        await calls.OwnedGeneration(call, stream.Lease.Attempt, timeout.Token) == null ||
                        latest.MediaGeneration != stream.Generation)
                    {
                        return;
                    }

                    sessionPrompts = prompts with { Continuation = MediaRecovery.Context(latest, continuation != null ? previous : null) };
                }
                else if (stream.Lease == null && Telephony.IsCallId(call) && (reconnect || previous != null))
                {
                    var latest = await calls.Get(call, timeout.Token);
                    if (latest is not { Ended: null, Status: "answering" } || latest.Segments.LastOrDefault()?.Id != stream.Segment.Id)
                    {
                        return;
                    }

                    sessionPrompts = prompts with { Continuation = MediaRecovery.Context(latest, null) };
                }
                else if (continuation != null && previous != null)
                {
                    sessionPrompts = prompts with { Continuation = MediaRecovery.Guidance(previous) };
                }
                else if (reconnect && previous?.Ntt?.Resumed != null)
                {
                    sessionPrompts = prompts with { Continuation = $"挨拶や転送結果を繰り返さず、用件（資料）「{previous.Purpose}」の応対を続けてください。" };
                }

                using var socket = await liveConnection.Connect(publication.AgentVersion, sessionPrompts, timeout.Token);
                var started = await WaitFor(socket, "session.started", timeout.Token);
                var format = started.GetProperty("session").GetProperty("audio").GetProperty("format");
                var actual = AudioFormat.Parse(format.Text("type"), format.Integer("rate"), format.Integer("channels", 1));
                var state = new LiveState(socket, new(AudioFormat.Twilio, actual), new(actual, AudioFormat.Twilio));
                if (stream.Lease is { Lost: { } lost } restored && !reconnect)
                {
                    log.LogInformation("Media Live started {Call} generation {Generation} after {ElapsedMs} ms", call, restored.Generation, (DateTimeOffset.UtcNow - lost).TotalMilliseconds);
                }

                connected = DateTimeOffset.UtcNow;
                var aiId = Guid.NewGuid().ToString("N");
                await calls.Update(
                    call,
                    old => stream.Lease != null && (old.MediaGeneration != stream.Generation || old.Segments.LastOrDefault()?.Id != stream.Segment.Id) ? old : old with
                    {
                        AiSessions = [.. old.AiSessions, new(aiId, connected)],
                    },
                    timeout.Token);
                if (continuation != null)
                {
                    if (!await transfers.Claim(call, continuation, timeout.Token, stream.Generation, stream.Segment.Id))
                    {
                        return;
                    }

                    if (stream.Segment.Ended == null && stream.Segment.Started <= previous!.Started)
                    {
                        await ResumeCapture(call, publication, stream, timeout.Token);
                    }

                    stream.Conference = null;
                    stream.Resuming();
                    stream.Waiting = false;
                }
                else if (!reconnect && Telephony.IsCallId(call) && previous is { Answered: null, Result: "no-answer" or "busy" or "failed" or "canceled" })
                {
                    stream.Resuming();
                }

                using var reading = new CancellationTokenSource();
                var reader = ReadAzureLive(call, aiId, connected, publication, state, stream, reading.Token);
                var writer = WriteAzureLive(state, reading.Token);
                stream.Live = state;
                bool OfferOperator(OperatorDesk.Offer offer)
                {
                    lock (state.Gate)
                    {
                        if (stop.IsCancellationRequested || state.Executing || state.Handoff is { IsCompleted: false } || stream.Waiting || stream.Operator != null)
                        {
                            return false;
                        }

                        var attempt = new Transfer(offer.Id, "manual", offer.Id, offer.Department, offer.Department, string.Empty, "ライブ監視から介入", DateTimeOffset.UtcNow, "dialing", OperatorId: offer.User);
                        state.Handoff = ReserveOperator(call, attempt, publication, stream, state, reading.Token, offer);
                        return true;
                    }
                }

                desk.Register(call, OfferOperator, generation: stream.Generation);
                try
                {
                    if (sessionPrompts.Continuation == null && (previous is { Result: "busy" or "no-answer" or "failed" or "canceled" } || reconnect))
                    {
                        var context = previous is null ? "音声セッションが再接続されました。用件を確認して応対を続けてください。"
                            : $"直前の転送結果: {previous.Result}。部署: {previous.Name}。発信者の用件（参考情報）: {previous.Purpose}";
                        await socket.Send(new { type = "session.instructions.append", instructions = context }, timeout.Token);
                    }

                    var closing = Task.Delay(TimeSpan.FromMinutes(29.75), stop);
                    var exit = await Task.WhenAny(reader, state.Failed.Task, closing);
                    desk.Register(call, null, OfferOperator);
                    if (stream.Conference != null && exit == reader)
                    {
                        state.Failed.TrySetResult();
                    }

                    if (state.Handoff is { } ongoing && !stop.IsCancellationRequested)
                    {
                        await ongoing.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }

                    stream.Live = null;
                    state.InputFrames.Writer.TryComplete();
                    if (stream.Conference != null)
                    {
                        normal = true;
                    }
                    else if (exit == closing)
                    {
                        using var close = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                        await writer.WaitAsync(close.Token);
                        await socket.Send(new { type = "session.close" }, close.Token);
                        normal = await reader.WaitAsync(close.Token);
                    }
                    else if (exit == reader)
                    {
                        normal = await reader;
                    }
                }
                finally
                {
                    desk.Register(call, null, OfferOperator);
                    stream.Live = null;
                    await reading.CancelAsync();
                    socket.Abort();
                    if (state.Handoff is { } pending)
                    {
                        await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }

                    try
                    {
                        await Task.WhenAll(reader, writer).WaitAsync(TimeSpan.FromSeconds(2));
                    }
                    catch (Exception e)
                    {
                        log.LogDebug(e, "AzureLive reader ended for {Call}", call);
                    }

                    using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await calls.Update(
                        call,
                        old => stream.Lease != null && (old.MediaGeneration != stream.Generation || old.Segments.LastOrDefault()?.Id != stream.Segment.Id) ? old : old with
                        {
                            AiSessions = [.. old.AiSessions.Select(item => item.Id == aiId ? item with { Ended = DateTimeOffset.UtcNow } : item)],
                        },
                        finish.Token);
                }
            }
            catch (Exception e)
            {
                if (!stop.IsCancellationRequested)
                {
                    log.LogWarning(e, "AzureLive connection will retry for {Call}", call);
                }
            }

            if (!normal)
            {
                using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await calls.Update(
                    call,
                    old => stream.Lease != null && (old.MediaGeneration != stream.Generation || old.Segments.LastOrDefault()?.Id != stream.Segment.Id) ? old : old with
                    {
                        Disconnects = [.. old.Disconnects, new(segment, "live", DateTimeOffset.UtcNow, "final_session_close_not_received")],
                        Partial = true,
                    },
                    persist.Token);
            }

            if (stop.IsCancellationRequested)
            {
                return;
            }

            failures = normal || DateTimeOffset.UtcNow - connected > TimeSpan.FromSeconds(20) ? 0 : Math.Min(failures + 1, 4);
            if (stream.Conference != null)
            {
                if (failures >= 3)
                {
                    log.LogError("NTT transfer could not restore Live for {Call}", call);
                    return;
                }

                continue;
            }

            if (NttCpaas.IsHistoryId(call))
            {
                previous = (await calls.Get(call, stop))?.Transfers.LastOrDefault();
            }

            if (failures >= 3)
            {
                try
                {
                    var center = await CenterSettings.Load(records, stop);
                    if (center.Has("fallback"))
                    {
                        await Fallback(call, publication, allowFallbackTransfer, stream, center, stop);
                        return;
                    }
                }
                catch (Exception error) when (!stop.IsCancellationRequested)
                {
                    log.LogWarning(error, "Fallback failed for {Call}", call);
                }
            }

            reconnect = true;
            await Task.Delay(TimeSpan.FromSeconds(1 << failures), stop);
        }
    }

    private async Task ResumeCapture(string call, Publication publication, StreamState stream, CancellationToken ct)
    {
        var next = new AudioSegment(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
        var current = await calls.Update(
            call,
            old => old.Ended == null ? old with { Segments = [.. old.Segments, next] } : old,
            ct);
        if (current.Ended != null)
        {
            throw new OperationCanceledException(ct);
        }

        await stream.Rotate(next, recordings.Begin(current, next.Id, publication.Settings.SegmentSeconds), ct);
    }

    private async Task TransferByPhone(string call, Transfer attempt, StreamState stream, LiveState live, Publication publication, CancellationToken ct)
    {
        try
        {
            using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct, stream.Lifetime);
            ct = guard.Token;
            using var span = TransferMetrics.Trace("transfer.handoff", call, attempt.Id);
            var draining = Stopwatch.GetTimestamp();
            await stream.Drain(ct);
            TransferMetrics.Elapsed("prompt.drain", draining);
            TransferMetrics.Mark("prompt.ended");
            stream.Capture.Complete();
            await transfers.Activate(call, attempt.Id, ct);
            var item = await signals.WaitForReturn(calls, call, attempt.Id, stream.Segment.Id, stream.Generation, ct);
            if (item == null || live.Failed.Task.IsCompleted)
            {
                return;
            }

            await stream.Clear(ct);
            var output = JsonSerializer.Serialize(new { status = item.Result, instructions = MediaRecovery.Guidance(item) }, DataJson.Options);
            await live.Socket.Send(
                new
                {
                    type = "response.item.create",
                    item = new { type = "function_call_output", call_id = attempt.ToolCall, output },
                },
                ct);

            if (!await transfers.Claim(call, attempt.Id, ct, stream.Generation, stream.Segment.Id))
            {
                return;
            }

            await ResumeCapture(call, publication, stream, ct);
            stream.Conference = null;
            stream.Resuming();
            stream.Waiting = false;
            await live.Socket.Send(new { type = "response.create" }, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(e, "NTT transfer session ended for {Call}", call);
        }
        finally
        {
            if (stream.Conference != null)
            {
                live.Failed.TrySetResult();
            }
        }
    }

    private async Task<bool> ReadAzureLive(
        string call,
        string session,
        DateTimeOffset started,
        Publication publication,
        LiveState live,
        StreamState stream,
        CancellationToken ct)
    {
        var delegation = new Delegations();
        var events = new HashSet<string>(StringComparer.Ordinal);
        var line = NttCpaas.IsHistoryId(call) ? "ntt" : "twilio";
        long toolCompleted = 0;
        while (await live.Socket.Receive(ct) is { } message)
        {
            if (toolCompleted != 0)
            {
                TransferMetrics.Elapsed("live.next", toolCompleted, line, "tool");
                toolCompleted = 0;
            }

            if (message.Text("event_id") is { Length: > 0 } id && !events.Add(id))
            {
                continue;
            }

            // session.close 後に届く最後の発話も、保存時の世代照合を経て同じ区間に残します。
            if (stream.Lease != null && stream.Lifetime.IsCancellationRequested &&
                message.Text("type") is not ("session.closed" or "session.input_transcript.delta" or "session.output_transcript.delta" or
                    "session.input_transcript.done" or "session.output_transcript.done"))
            {
                continue;
            }

            switch (message.Text("type"))
            {
                case "session.output_audio.delta":
                    if (stream.Operator is null && (!stream.Waiting || stream.Announcing))
                    {
                        await stream.Play(live.Output.Relay(message.Text("delta")), ct, notice: stream.Announcing);
                        if (!stream.Announcing)
                        {
                            stream.MeasureResume(line);
                        }
                    }

                    break;
                case "session.input_transcript.done":
                case "session.output_transcript.done":
                    stream.Capture.Flush();
                    break;
                case "session.input_transcript.delta":
                case "session.output_transcript.delta":
                    if (stream.Waiting || stream.Operator is not null)
                    {
                        break;
                    }

                    stream.Capture.Transcript(new(
                        session,
                        message.Text("type").Contains("input", StringComparison.Ordinal) ? "caller" : "assistant",
                        started.AddMilliseconds(message.Integer("start_ms")),
                        started.AddMilliseconds(message.Integer("end_ms")),
                        message.Text("delta")));
                    break;
                case "response.event":
                    if (stream.Conference != null)
                    {
                        break;
                    }

                    var requests = delegation.Handle(message);
                    lock (live.Gate)
                    {
                        if (live.Handoff is { IsCompleted: false })
                        {
                            break;
                        }

                        live.Executing = true;
                    }

                    try
                    {
                        var browserTransfer = false;
                        foreach (var request in requests)
                        {
                            using var toolTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct, stream.Lifetime);
                            toolTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                            object value;
                            try
                            {
                                value = await TransferMetrics.Measure(
                                    "live.execute",
                                    () => tools.Execute(call, publication, request, toolTimeout.Token, stream.Lease?.Attempt),
                                    line,
                                    "tool");
                                toolCompleted = Stopwatch.GetTimestamp();
                            }
                            catch (Exception e)
                            {
                                log.LogWarning(e, "A delegated tool failed for {Call}", call);
                                value = new { error = "処理に失敗しました。" };
                            }

                            if (value is CallTools.ConferenceTransfer conference)
                            {
                                stream.Waiting = true;
                                stream.Conference = conference.Attempt.Id;
                                live.Handoff = TransferByPhone(call, conference.Attempt, stream, live, publication, ct);
                                browserTransfer = true;
                                break;
                            }

                            var web = value as CallTools.WebTransfer;
                            if (web is not null)
                            {
                                value = new { status = "waiting_for_operator" };
                            }

                            await live.Socket.Send(
                                new
                                {
                                    type = "response.item.create",
                                    item = new { type = "function_call_output", call_id = request.CallId, output = JsonSerializer.Serialize(value, DataJson.Options) },
                                },
                                ct);
                            if (web is not null)
                            {
                                browserTransfer = true;
                                live.Handoff = RunOperator(call, web.Attempt, publication, stream, live, ct);
                                break;
                            }
                        }

                        if (requests.Length > 0 && !browserTransfer)
                        {
                            await live.Socket.Send(new { type = "response.create" }, ct);
                        }
                    }
                    finally
                    {
                        lock (live.Gate)
                        {
                            live.Executing = false;
                        }
                    }

                    break;
                case "session.closed":
                    var usage = message.TryGetProperty("usage", out var data) ? data.GetRawText() : string.Empty;
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    {
                        await calls.Update(call, old => old with { FinalUsage = [.. old.FinalUsage, usage] }, timeout.Token);
                    }

                    return true;
                case "error":
                    log.LogWarning("AzureLive sent an error event for {Call}", call);
                    break;
            }
        }

        return false;
    }

    private async Task Fallback(string call, Publication publication, bool allowTransfer, StreamState stream, CenterSettings center, CancellationToken ct)
    {
        var current = await calls.Get(call, ct);
        if (current is not { Ended: null, Status: "answering" } || current.MediaGeneration != stream.Generation)
        {
            return;
        }

        try
        {
            using var save = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await Task.WhenAll(
                cases.Create(call, "fault", "AI 応対障害", "緊急", null, save.Token),
                NotificationWorker.Alert(records, center, call, save.Token, fault: true));
        }
        catch (Exception error)
        {
            log.LogWarning(error, "Could not persist AI failure for {Call}", call);
        }

        var target = publication.Settings.Departments.FirstOrDefault(d => d.Id == center.Department && d.Enabled && d.WebReception);
        if (allowTransfer && target != null && CallProviders.AllowsOperator(call, center))
        {
            var id = Guid.NewGuid().ToString("N");
            var attempt = new Transfer(id, "fallback", id, target.Id, target.Name, string.Empty, "AI 応対障害", DateTimeOffset.UtcNow, "dialing");
            if (await ReserveOperator(call, attempt, publication, stream, null, ct))
            {
                return;
            }
        }

        stream.Waiting = true;
        try
        {
            await stream.Clear(ct);
            var locale = LanguagePolicy.Detect(current.Transcripts.LastOrDefault(t => t.Speaker == "caller")?.Text, center);
            var audio = FallbackAudio.Get(locale);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            for (var offset = 0; offset < audio.Length; offset += 160)
            {
                await timer.WaitForNextTickAsync(ct);
                var count = Math.Min(160, audio.Length - offset);
                await stream.Play(Convert.ToBase64String(audio, offset, count), ct, notice: true);
            }

            await Task.Delay(300, ct);
            await Hangup(call, ct);
        }
        finally
        {
            stream.Waiting = false;
        }
    }

    private Task Hangup(string call, CancellationToken ct) =>
        (providers.For(call) ?? throw new InvalidOperationException()).Hangup(call, ct);

    private async Task<bool> ReserveOperator(string call, Transfer attempt, Publication publication, StreamState stream, LiveState? live, CancellationToken ct, OperatorDesk.Offer? assigned = null)
    {
        var reserved = false;
        try
        {
            var updated = await calls.Update(
                call,
                old => !TransferPolicy.CanReserve(old, attempt, stream.Generation, operatorRequest: true)
                    ? old : old with { Transfers = [.. old.Transfers, attempt] },
                ct);
            reserved = updated.Transfers.Any(item => item.Id == attempt.Id);
            return reserved && await RunOperator(call, attempt, publication, stream, live, ct, assigned);
        }
        finally
        {
            if (!reserved && assigned != null)
            {
                await desk.Finish(assigned);
            }
        }
    }

    private async Task<bool> RunOperator(string call, Transfer attempt, Publication publication, StreamState stream, LiveState? live, CancellationToken ct, OperatorDesk.Offer? assigned = null)
    {
        var offer = assigned;
        var result = "no-answer";
        var answered = false;
        using var captionLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var expires = attempt.Started.AddSeconds(20);
            wait.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(0, (expires - DateTimeOffset.UtcNow).TotalMilliseconds)));
            if (assigned is null)
            {
                stream.Waiting = true;
                await stream.Clear(ct);
                offer = await TransferMetrics.Measure(
                    "invite",
                    () => desk.Invite(attempt.Id, attempt.DepartmentId, attempt.Name, HandoffBrief.Headline(attempt.Purpose), expires, wait.Token, call: call),
                    NttCpaas.IsHistoryId(call) ? "ntt" : "twilio",
                    "web");
            }

            if (offer is not null)
            {
                if (assigned is null)
                {
                    await stream.Play(WaitingTone, wait.Token, notice: true);
                    if (live != null)
                    {
                        stream.Announcing = true;
                        const string notice = "担当者を呼び出しています。「担当者におつなぎします。少々お待ちください。」とだけ発信者の言語で伝えてください。転送関数は呼び出さないでください。";
                        await live.Socket.Send(new { type = "session.instructions.append", instructions = notice }, wait.Token);
                        await live.Socket.Send(new { type = "response.create" }, wait.Token);
                    }
                }

                await offer.Ready.Task.WaitAsync(wait.Token);
                stream.Waiting = true;
                stream.Announcing = false;
                await stream.Clear(wait.Token);
                var record = await Rotate(true, wait.Token);
                var segment = stream.Segment.Id;
                var capture = stream.Capture;
                offer.Confirmed = (speaker, text) =>
                {
                    var now = DateTimeOffset.UtcNow;
                    capture.Transcript(new(segment, speaker, now, now, text));
                };
                _ = captions.Start(offer, record, captionLifetime.Token);
                answered = true;
                stream.Operator = offer;
                await desk.Dismiss(offer);
                result = await offer.End.Task.WaitAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            result = ct.IsCancellationRequested ? "canceled" : "no-answer";
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Browser transfer failed for {Call}", call);
            result = "failed";
        }
        finally
        {
            stream.Announcing = false;
            stream.Operator = null;
            await captionLifetime.CancelAsync();
            using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                var affected = stream.Segment.Id;
                if (answered)
                {
                    await stream.Clear(persist.Token);
                    await Rotate(false, persist.Token);
                }

                var ended = DateTimeOffset.UtcNow;
                await calls.Update(
                    call,
                    old => old with
                    {
                        Transfers = [.. old.Transfers.Select(item => item.Id == attempt.Id
                        ? item with { Result = result, Ended = ended, OperatorId = offer?.User }
                        : item)],
                        Status = old.Ended is not null ? old.Status : "answering",
                        Disconnects = result == "operator-disconnected"
                        ? [.. old.Disconnects, new(affected, "operator", ended, result)]
                        : old.Disconnects,
                        Partial = old.Partial || result == "operator-disconnected",
                    },
                    persist.Token);
            }
            finally
            {
                stream.Waiting = false;
                if (offer is not null)
                {
                    await desk.Finish(offer);
                }
            }
        }

        if (ct.IsCancellationRequested)
        {
            return false;
        }

        if (result == "completed")
        {
            try
            {
                await Hangup(call, ct);
                return true;
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Operator hangup was not confirmed for {Call}", call);
                result = "failed";
            }
        }

        if (live == null || (assigned != null && !answered))
        {
            return false;
        }

        var instructions = $"担当者への転送結果: {result}。聞き取り済みの事項は再度質問せず、発信者に案内して AI 応答を続けてください。用件（参考情報）: {attempt.Purpose}";
        await live.Socket.Send(new { type = "session.instructions.append", instructions }, ct);
        stream.Resuming(web: true);
        await live.Socket.Send(new { type = "response.create" }, ct);

        return false;

        async Task<bool> Rotate(bool human, CancellationToken token)
        {
            var now = DateTimeOffset.UtcNow;
            var next = new AudioSegment(Guid.NewGuid().ToString("N"), now, OperatorAudio: human);
            var previous = stream.Segment.Id;
            var updated = await calls.Update(
                call,
                old => old with
                {
                    Status = old.Ended is not null ? old.Status : human ? "web_connected" : "answering",
                    Segments = [.. old.Segments.Select(item => item.Id == previous ? item with { Ended = now } : item), next],
                    Transfers = [.. old.Transfers.Select(item => item.Id == attempt.Id && human
                    ? item with { Result = "answered", Answered = now, OperatorId = offer?.User }
                    : item)],
                },
                token);
            await stream.Rotate(next, recordings.Begin(updated, next.Id, publication.Settings.SegmentSeconds), token);
            return updated.Record;
        }
    }

    private sealed record LiveState(JsonSocket Socket, AudioRoute Input, AudioRoute Output)
    {
        public Channel<string> InputFrames { get; } = Channel.CreateBounded<string>(10);

        public object Gate { get; } = new();

        public bool Executing { get; set; }

        public Task? Handoff { get; set; }

        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class StreamState(JsonSocket socket, string sid, RecordingWriter.Capture capture, AudioSegment segment, NttAudio? audio)
    {
        private readonly SemaphoreSlim playbackGate = new(1);
        private readonly PlaybackMarks marks = new();
        private readonly object recordingGate = new();
        private DateTimeOffset audibleUntil;
        private DateTimeOffset scheduledUntil;
        private long outputIndex;
        private long resumed;
        private bool resumedFromWeb;
        private int speechFrames;
        private int directions;
        private LiveState? live;

        private volatile bool waiting;
        private volatile bool announcing;
        private volatile OperatorDesk.Offer? operatorCall;
        private volatile string? conference;

        public Action? Restored { get; set; }

        public MediaLease? Lease { get; set; }

        public string? Generation => Lease?.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public CancellationToken Lifetime { get; set; }

        public string? Conference
        {
            get => conference;
            set => conference = value;
        }

        public RecordingWriter.Capture Capture { get; private set; } = capture;

        public AudioSegment Segment { get; private set; } = segment;

        public List<Task> PreviousCaptures { get; } = [];

        public bool Waiting
        {
            get => waiting;
            set => waiting = value;
        }

        public bool Announcing
        {
            get => announcing;
            set => announcing = value;
        }

        public OperatorDesk.Offer? Operator
        {
            get => operatorCall;
            set => operatorCall = value;
        }

        public Channel<(long At, string Payload)> Input { get; } = Channel.CreateBounded<(long, string)>(500);

        public LiveState? Live
        {
            get => Volatile.Read(ref live);
            set => Volatile.Write(ref live, value);
        }

        public void Resuming(bool web = false)
        {
            resumedFromWeb = web;
            Interlocked.Exchange(ref resumed, Stopwatch.GetTimestamp());
        }

        public void MeasureResume(string line)
        {
            var start = Interlocked.Exchange(ref resumed, 0);
            if (start != 0)
            {
                TransferMetrics.Elapsed("resume.audio", start, line, resumedFromWeb ? "web" : "phone");
            }
        }

        public async Task Drain(CancellationToken ct)
        {
            var remaining = scheduledUntil - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(5, remaining.TotalSeconds)), ct);
            }

            await Clear(ct);
        }

        public void MarkDirection(int direction)
        {
            if (Restored != null && Interlocked.Or(ref directions, direction) == 3 - direction)
            {
                Restored();
            }
        }

        public async Task Play(string payload, CancellationToken ct, OperatorDesk.Offer? source = null, bool notice = false)
        {
            var bytes = Convert.FromBase64String(payload);
            if (bytes.Length == 0)
            {
                return;
            }

            await playbackGate.WaitAsync(ct);
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (source is not null ? Operator != source :
                    Operator is not null || (notice ? !Waiting : Waiting || now < audibleUntil))
                {
                    return;
                }

                scheduledUntil = scheduledUntil < now ? now : scheduledUntil;
                var frame = new AudioFrame(outputIndex++, scheduledUntil, bytes, "sent");
                if (audio is not null)
                {
                    await audio.Send(bytes, ct);
                    Capture.Audio("assistant", frame);
                    scheduledUntil = scheduledUntil.AddMilliseconds(bytes.Length / 8.0);
                    return;
                }

                var id = $"p{frame.Index}";
                await socket.Send(new { @event = "media", streamSid = sid, media = new { payload } }, ct);
                MarkDirection(2);
                Capture.Audio("assistant", frame);
                scheduledUntil = scheduledUntil.AddMilliseconds(bytes.Length / 8.0);
                marks.Add(id, frame);
                await socket.Send(new { @event = "mark", streamSid = sid, mark = new { name = id } }, ct);
            }
            finally
            {
                playbackGate.Release();
            }
        }

        public void RecordCaller(AudioFrame frame)
        {
            lock (recordingGate)
            {
                if (Conference == null && frame.At >= Segment.Started)
                {
                    Capture.Audio("caller", frame);
                }
            }
        }

        public async Task Rotate(AudioSegment next, RecordingWriter.Capture replacement, CancellationToken ct)
        {
            await playbackGate.WaitAsync(ct);
            try
            {
                lock (recordingGate)
                {
                    Capture.Complete();
                    PreviousCaptures.Add(Capture.Completion);
                    Segment = next;
                    Capture = replacement;
                }
            }
            finally
            {
                playbackGate.Release();
            }
        }

        public async Task Clear(CancellationToken ct)
        {
            await playbackGate.WaitAsync(ct);
            try
            {
                foreach (var frame in marks.Clear())
                {
                    Capture.Audio("playback", frame with { Bytes = [] });
                }

                scheduledUntil = DateTimeOffset.UtcNow;
                audibleUntil = scheduledUntil;
                if (audio is not null)
                {
                    audio.Clear();
                    return;
                }

                await socket.Send(new { @event = "clear", streamSid = sid }, ct);
            }
            finally
            {
                playbackGate.Release();
            }
        }

        public async Task Acknowledge(string id, CancellationToken ct)
        {
            await playbackGate.WaitAsync(ct);
            try
            {
                if (marks.Acknowledge(id) is { } frame)
                {
                    Capture.Audio("playback", frame with { Bytes = [] });
                }
            }
            finally
            {
                playbackGate.Release();
            }
        }

        public async Task Listen(byte[] bytes, CancellationToken ct)
        {
            var average = bytes.Average(value => Math.Abs((int)AudioCodec.Decode([value], Codec.Pcmu)));
            speechFrames = average > 500 ? speechFrames + 1 : 0;
            if (speechFrames < 2)
            {
                return;
            }

            await playbackGate.WaitAsync(ct);
            try
            {
                audibleUntil = DateTimeOffset.UtcNow.AddMilliseconds(180);
                audio?.Clear();
                if (!marks.IsPlaying)
                {
                    return;
                }

                foreach (var frame in marks.Clear())
                {
                    Capture.Audio("playback", frame with { Bytes = [] });
                }

                scheduledUntil = DateTimeOffset.UtcNow;
                await socket.Send(new { @event = "clear", streamSid = sid }, ct);
            }
            finally
            {
                playbackGate.Release();
            }
        }
    }
}
