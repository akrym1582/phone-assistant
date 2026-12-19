using System.Net.Http.Headers;
using System.Text.Json;
using Azure.Core;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>
/// 終話後に復元された担当者区間を Speech に送り、録音の再生と独立して認識結果を保存します。
/// </summary>
/// <param name="options">文字起こしを有効にする Speech リソースの設定。</param>
/// <param name="calls">録音の復元と通話の終了を確認する履歴。</param>
/// <param name="audio">着信時の録音条件に従い保存された WAV の取得元。</param>
/// <param name="credential">Speech にアクセスするアプリの資格情報。</param>
/// <param name="http">Speech 用の HTTPS クライアントを生成する窓口。</param>
/// <param name="log">録音には影響しない文字起こしの障害を記録するログ。</param>
/// <param name="records">認識時に有効な言語を取得する設定ストア。</param>
internal sealed class OperatorTranscription(
    PhoneOptions options, Calls calls, IAudioStore audio, TokenCredential credential,
    IHttpClientFactory http, ILogger<OperatorTranscription> log, IRecords records) : BackgroundService
{
    /// <summary>保存済みの担当者音声を終了後にだけ認識します。</summary>
    /// <param name="endpoint">検証済みの Speech API。</param>
    /// <param name="stoppingToken">停止通知。</param>
    /// <returns>認識と履歴保存の完了。</returns>
    internal async Task Scan(Uri endpoint, CancellationToken stoppingToken)
    {
        await foreach (var call in calls.Candidates("c.data.recordingReady AND c.data.record AND EXISTS(SELECT VALUE s FROM s IN c.data.segments WHERE s.operatorAudio AND s.available AND IS_NULL(s.transcriptionStatus))", stoppingToken))
        {
            if (!call.Record || !call.RecordingReady || call.Ended is null ||
                call.Started.AddDays(call.RetentionDays) <= DateTimeOffset.UtcNow)
            {
                continue;
            }

            foreach (var segment in call.Segments.Where(s => s.OperatorAudio && s.Available && s.TranscriptionStatus is null))
            {
                await Process(call, segment, endpoint, stoppingToken);
            }
        }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Uri.TryCreate(options.OperatorSpeechEndpoint, UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || !origin.IsDefaultPort || origin.UserInfo.Length != 0 ||
            !origin.Host.EndsWith(".cognitiveservices.azure.com", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(options.OperatorSpeechEndpoint))
            {
                log.LogWarning("The operator transcription endpoint must be an Azure Speech resource HTTPS URL");
            }

            return;
        }

        var endpoint = new Uri(origin, "/speechtotext/transcriptions:transcribe?api-version=" + Uri.EscapeDataString(options.OperatorSpeechApiVersion));
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await Scan(endpoint, stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(e, "Operator transcription scan will retry");
            }
        }
    }

    private async Task Process(CallRecord record, AudioSegment segment, Uri endpoint, CancellationToken ct)
    {
        var call = record.Id;
        Transcript[] phrases = [];
        var status = "completed";
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await using var wav = await RecordingWave.Open(audio, record, segment, deadline.Token);
                    if (wav is null)
                    {
                        return;
                    }

                    phrases = await Transcribe(segment, wav, endpoint, deadline.Token);
                    break;
                }
                catch (HttpRequestException e) when (attempt < 2 && e.StatusCode is null or System.Net.HttpStatusCode.TooManyRequests or >= System.Net.HttpStatusCode.InternalServerError)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2 << attempt), deadline.Token);
                }
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(e, "Operator transcription failed for {Call} segment {Segment}", call, segment.Id);
            status = "failed";
        }

        await calls.Update(
            call,
            old => old.RecordingReady && old.Segments.Any(item => item.Id == segment.Id && item.Available && item.TranscriptionStatus is null &&
                    item.PlaybackRevision == segment.PlaybackRevision)
                ? (phrases.Length > 0 ? old.RefreshAnalysis() : old) with
                {
                    Segments = [.. old.Segments.Select(item => item.Id == segment.Id ? item with { TranscriptionStatus = status } : item)],
                    Transcripts = phrases.Length == 0 ? old.Transcripts :
                        [.. old.Transcripts.Where(item => item.Segment != segment.Id).Concat(phrases).OrderBy(item => item.At)],
                }
                : old,
            ct);
    }

    private async Task<Transcript[]> Transcribe(AudioSegment segment, Stream wav, Uri endpoint, CancellationToken ct)
    {
        var token = await credential.GetTokenAsync(new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]), ct);
        using var client = http.CreateClient("OperatorSpeech");
        using var body = new MultipartFormDataContent();
        var file = new StreamContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        body.Add(file, "audio", "phone.wav");
        var locales = LanguagePolicy.Locales(await CenterSettings.Load(records, ct));
        var definition = JsonSerializer.Serialize(new { locales, channels = new[] { 0, 1 } });
        body.Add(new StringContent(definition, System.Text.Encoding.UTF8, "application/json"), "definition");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = body };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var payload = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return [.. payload.RootElement.GetProperty("phrases").EnumerateArray()
            .Where(phrase => phrase.TryGetProperty("channel", out _) && phrase.Text("text").Length > 0)
            .Select(phrase =>
            {
                var at = segment.Started.AddMilliseconds(phrase.Integer("offsetMilliseconds"));
                return new Transcript(
                    segment.Id,
                    phrase.Integer("channel") == 0 ? "caller" : "operator",
                    at,
                    at.AddMilliseconds(phrase.Integer("durationMilliseconds")),
                    phrase.Text("text"));
            })];
    }
}
