using System.Text.Json;
using System.Threading.Channels;
using Azure.Core;
using Microsoft.CognitiveServices.Speech;
using Microsoft.CognitiveServices.Speech.Audio;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>担当者区間の両話者を独立して認識し、逐次字幕を音声接続へ返します。</summary>
/// <param name="options">ライブ認識に使う Speech リソースの設定。</param>
/// <param name="credential">Speech リソースのトークンを取得するアプリの資格情報。</param>
/// <param name="log">発話を含めずに認識障害を記録するログ。</param>
/// <param name="records">有効な言語を取得する設定ストア。</param>
public sealed class OperatorLiveCaptions(PhoneOptions options, TokenCredential credential, ILogger<OperatorLiveCaptions> log, IRecords records)
{
    /// <summary>通話の録音条件と Speech の設定を確認し、音声中継と独立して認識を開始します。</summary>
    /// <param name="offer">認証された担当者用の音声接続と入出力のキュー。</param>
    /// <param name="record">着信時に確定した録音の有効状態。</param>
    /// <param name="ct">担当者区間が終了したら認識とトークン更新を停止するトークン。</param>
    /// <returns>設定による終了または認識の停止までを表すタスク。</returns>
    internal Task Start(OperatorDesk.Offer offer, bool record, CancellationToken ct)
    {
        if (!record)
        {
            Status(offer, "unrecorded");
            return Task.CompletedTask;
        }

        if (!Uri.TryCreate(options.OperatorSpeechEndpoint, UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps ||
            !origin.Host.EndsWith(".cognitiveservices.azure.com", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(options.OperatorSpeechResourceId) ||
            !options.OperatorSpeechResourceId.StartsWith("/subscriptions/", StringComparison.OrdinalIgnoreCase) ||
            !options.OperatorSpeechResourceId.EndsWith("/providers/Microsoft.CognitiveServices/accounts/" + origin.Host.Split('.')[0], StringComparison.OrdinalIgnoreCase))
        {
            Status(offer, "unconfigured");
            return Task.CompletedTask;
        }

        var endpoint = new UriBuilder(origin)
        {
            Scheme = "wss",
            Port = origin.IsDefaultPort ? -1 : origin.Port,
            Path = "/stt/speech/recognition/conversation/cognitiveservices/v1",
            Query = string.Empty,
            Fragment = string.Empty,
        }.Uri;
        var feed = new Feed();
        offer.CaptionAudio = feed;
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        return Task.Run(Run, CancellationToken.None);

        async Task Run()
        {
            using (lifetime)
            {
                await Recognize(offer, feed, endpoint, lifetime.Token);
            }
        }
    }

    private static void Status(OperatorDesk.Offer offer, string status) =>
        offer.Captions.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(new { type = "captionStatus", status }));

    private async Task Recognize(OperatorDesk.Offer offer, Feed feed, Uri endpoint, CancellationToken ct)
    {
        using var workers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var languages = CenterSettings.Load(records, workers.Token);
        var caller = Pump(feed.Caller.Reader, "caller");
        var agent = Pump(feed.Operator.Reader, "operator");

        try
        {
            var finished = await Task.WhenAny(caller, agent, failed.Task);
            await finished;
            if (!ct.IsCancellationRequested)
            {
                log.LogWarning("Live operator caption recognition stopped");
            }
        }
        catch (Exception e)
        {
            if (!ct.IsCancellationRequested)
            {
                log.LogWarning("Live operator captions failed ({ErrorType})", e.GetType().Name);
            }
        }
        finally
        {
            offer.CaptionAudio = null;
            await workers.CancelAsync();
            try
            {
                await Task.WhenAll(caller, agent);
            }
            catch (Exception)
            {
                // The recognition failure was handled above. Audio and recording remain active.
            }

            if (!ct.IsCancellationRequested)
            {
                Status(offer, "error");
            }
        }

        async Task Pump(ChannelReader<byte[]> audio, string speaker)
        {
            var token = workers.Token;
            token.ThrowIfCancellationRequested();
            var authorization = await Authorize(token);
            var locales = LanguagePolicy.Locales(await languages);
            var origin = locales.Length > 1 ? new Uri(endpoint, "/stt/speech/universal/v2") : endpoint;
            var config = SpeechConfig.FromEndpoint(origin);
            config.AuthorizationToken = authorization.Value;
            if (locales.Length > 1)
            {
                config.SetProperty(PropertyId.SpeechServiceConnection_LanguageIdMode, "Continuous");
            }
            else
            {
                config.SpeechRecognitionLanguage = locales[0];
            }

            using var format = AudioStreamFormat.GetWaveFormatPCM(8000, 16, 1);
            using var input = AudioInputStream.CreatePushStream(format);
            using var inputConfig = AudioConfig.FromStreamInput(input);
            using var recognizer = locales.Length > 1
                ? new SpeechRecognizer(config, AutoDetectSourceLanguageConfig.FromLanguages(locales), inputConfig)
                : new SpeechRecognizer(config, inputConfig);
            recognizer.Recognizing += (_, e) => Publish(e.Result.Text, false);
            recognizer.Recognized += (_, e) => Publish(e.Result.Text, true);
            recognizer.Canceled += (_, _) => failed.TrySetResult();
            recognizer.SessionStopped += (_, _) => failed.TrySetResult();

            try
            {
                await recognizer.StartContinuousRecognitionAsync().WaitAsync(TimeSpan.FromSeconds(10), token);
                if (Interlocked.Increment(ref started) == 2)
                {
                    Status(offer, "ready");
                    ready.TrySetResult();
                }

                await ready.Task.WaitAsync(token);
                var pcm = new byte[320];
                await foreach (var frame in audio.ReadAllAsync(token))
                {
                    token.ThrowIfCancellationRequested();
                    if (DateTimeOffset.UtcNow >= authorization.RefreshAt)
                    {
                        authorization = await Authorize(token);
                        recognizer.AuthorizationToken = authorization.Value;
                    }

                    for (var i = 0; i < frame.Length; i++)
                    {
                        AudioCodec.Encode(pcm.AsSpan(i * 2, 2), Codec.Pcm16, AudioCodec.Decode(frame.AsSpan(i, 1), Codec.Pcmu));
                    }

                    input.Write(pcm);
                }
            }
            finally
            {
                input.Close();
                try
                {
                    await recognizer.StopContinuousRecognitionAsync().WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (Exception)
                {
                    // Disposal still releases the native recognizer after a network interruption.
                }
            }

            void Publish(string text, bool final)
            {
                if (token.IsCancellationRequested || failed.Task.IsCompleted || (!final && string.IsNullOrWhiteSpace(text)))
                {
                    return;
                }

                if (final && !string.IsNullOrWhiteSpace(text))
                {
                    offer.Confirmed?.Invoke(speaker, text);
                }

                var caption = text.Length > 512 ? text[..512] : text;
                offer.Captions.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(new { type = "caption", speaker, text = caption, final }));
            }
        }
    }

    private async Task<(string Value, DateTimeOffset RefreshAt)> Authorize(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = await credential.GetTokenAsync(new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]), deadline.Token);
        var refreshAt = token.RefreshOn ?? token.ExpiresOn.AddMinutes(-5);
        return ($"aad#{options.OperatorSpeechResourceId}#{token.Token}", refreshAt);
    }

    /// <summary>音声中継を待たせず、認識側へ直近の音声を渡します。</summary>
    internal sealed class Feed
    {
        /// <summary>Gets the phone audio feed for the caller recognizer.</summary>
        internal Channel<byte[]> Caller { get; } = AudioChannel();

        /// <summary>Gets the transmitted microphone feed for the operator recognizer.</summary>
        internal Channel<byte[]> Operator { get; } = AudioChannel();

        private static Channel<byte[]> AudioChannel() => Channel.CreateBounded<byte[]>(new BoundedChannelOptions(50)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });
    }
}
