using System.Data.Common;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Azure.Storage.Blobs;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>
/// Cosmos DB Emulator と Azurite に接続して、通話履歴と録音が一連の処理として保存できることを確認します。
/// </summary>
[Trait("Category", "Integration")]
public sealed class StorageIntegrationTests
{
    /// <summary>
    /// 録音の一覧と削除を通話単位で行えることを、Azurite に別々の通話のファイルを置いて確認します。
    /// </summary>
    /// <returns>Blob の読み書き、一覧取得、削除と一時コンテナの後片付けが終わるまでのタスク。</returns>
    [Fact]
    public async Task AzuriteListsAndDeletesOnlyTheSelectedCallsAudio()
    {
        var blobs = CreateBlobService().GetBlobContainerClient($"phone-ci-{Guid.NewGuid():N}");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = deadline.Token;
        await blobs.CreateAsync(cancellationToken: ct);
        try
        {
            var audio = new BlobAudio(blobs);
            const string selected = "call-a/segment/playback.wav";
            const string other = "call-b/segment/playback.wav";
            var original = "RIFF"u8.ToArray();
            await audio.Put(selected, original, ct);
            await audio.Put(other, original, ct);

            List<string> matches = [];
            await foreach (var key in audio.List("call-a/", ct))
            {
                matches.Add(key);
                await audio.Delete(key, ct);
            }

            Assert.Equal(selected, Assert.Single(matches));
            Assert.Null(await audio.Get(selected, ct));
            Assert.Equal(original, await audio.Get(other, ct));
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await blobs.DeleteIfExistsAsync(cancellationToken: cleanup.Token);
        }
    }

    /// <summary>
    /// 公開設定を Cosmos に保存し、Blob へ書いた音声から WAV を復元して読み出せることを確認します。
    /// </summary>
    /// <returns>結合テストの実行と一時ストレージの削除が終わるまでのタスク。</returns>
    [Fact]
    public async Task PublishedSettingsAndRecoveredRecordingRoundTripThroughEmulators()
    {
        var cosmosConnection = Required("PHONE_ASSISTANT_COSMOS_CONNECTION_STRING");
        var cosmosSettings = new DbConnectionStringBuilder { ConnectionString = cosmosConnection };
        if (!cosmosSettings.TryGetValue("AccountEndpoint", out var endpoint) ||
            !Uri.TryCreate(endpoint.ToString(), UriKind.Absolute, out var cosmosUri) ||
            !cosmosUri.IsLoopback || cosmosUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("結合テストの Cosmos 接続先にはループバックの HTTPS URL を指定してください。");
        }

        var blobService = CreateBlobService();
        using var emulatorCertificate = X509Certificate2.CreateFromPem(File.ReadAllText(Required("PHONE_ASSISTANT_COSMOS_CA_FILE")));
        using var cosmos = new CosmosClient(cosmosConnection, new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            LimitToEndpoint = true,
            HttpClientFactory = () => CreateGatewayClient(cosmosUri, emulatorCertificate),
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = deadline.Token;
        var resourceName = $"phone-ci-{Guid.NewGuid():N}";
        var database = (await cosmos.CreateDatabaseAsync(resourceName, cancellationToken: ct)).Database;
        try
        {
            var blobs = blobService.GetBlobContainerClient(resourceName);
            await blobs.CreateAsync(cancellationToken: ct);
            try
            {
                var audio = new BlobAudio(blobs);
                var records = new CosmosRecords(database, audio);
                await records.InitializeEmulator(ct);
                await VerifyStorage(records, audio, blobService.Uri, ct);
                var now = DateTimeOffset.UtcNow;
                await records.Update<CustomerRecord>("customer", "same", _ => new("same", string.Empty, "顧客", string.Empty, [], string.Empty, 1), ct);
                await records.Update<CaseRecord>("case", "same", _ => new("same", "call", string.Empty, "案件", string.Empty, "未対応", string.Empty, string.Empty, null, now, now, null, 1, []), ct);
                using var customer = await database.GetContainer("customers").ReadItemStreamAsync("same", new("customer"), cancellationToken: ct);
                using var ticket = await database.GetContainer("cases").ReadItemStreamAsync("same", new("case"), cancellationToken: ct);
                Assert.True(customer.IsSuccessStatusCode);
                Assert.True(ticket.IsSuccessStatusCode);
                var lease = new MediaLease("NTtest", 1, "test", "opening", 0, now.AddSeconds(30), now.AddHours(1));
                await records.Update<MediaLease>("nttlease", lease.Id, _ => lease, ct);
                var contenders = Enumerable.Range(0, 4).Select(index =>
                    new CosmosRecords(database, audio).Update<MediaLease>("nttlease", lease.Id, old => old!.Owner == null ? old with { Owner = $"owner-{index}" } : old, ct));
                var owners = await Task.WhenAll(contenders);
                Assert.NotNull(owners[0].Owner);
                Assert.Single(owners.Select(o => o.Owner).Distinct());
                await VerifyTwilioOwnership(database, audio, ct);
                var entry = new AuditEntry("001", DateTimeOffset.UtcNow, "Tester", null, "History", null, 200);
                await records.Update<AuditEntry>("audit", entry.Id, _ => entry, ct);
                Assert.Equal(entry.Id, Assert.Single(await records.AuditPage("002", ct)).Id);
                Assert.Empty(await records.AuditPage(entry.Id, ct));
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await blobs.DeleteIfExistsAsync(cancellationToken: cleanup.Token);
            }
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await database.DeleteAsync(cancellationToken: cleanup.Token);
        }
    }

    private static async Task VerifyTwilioOwnership(Database database, IAudioStore audio, CancellationToken ct)
    {
        const string id = "CA00000000000000000000000000000002";
        var options = new PhoneOptions { PublicOrigin = "https://example.test", TwilioAuthToken = Guid.NewGuid().ToString("N") };
        var phone = new Telephony(options);
        TwilioRecovery Worker(CosmosRecords store) => new(new Calls(store), store, phone, options, TimeProvider.System, NullLogger<TwilioRecovery>.Instance);
        var records = new CosmosRecords(database, audio);
        var calls = new Calls(records);
        using var first = Worker(records);
        using var second = Worker(new CosmosRecords(database, audio));
        await calls.Start(id, "anonymous", Publication.Initial, ct);
        await first.Open(id, "案内", null, ct);
        var initial = (await calls.Get(id, ct))!;
        var token = phone.StreamToken(initial.Twilio!.Key(id));
        var owners = await Task.WhenAll(first.Accept(initial, token, ct), second.Accept(initial, token, ct));
        var owner = Assert.Single(owners, item => item != null)!;
        await calls.Update(id, old => old with { Status = "answering" }, ct);
        await Task.WhenAll(first.Redirect(id, owner.Attempt, ct), second.Redirect(id, owner.Attempt, ct));
        var next = (await calls.Get(id, ct))!;
        Assert.Equal(2, next.Twilio!.Generation);
        Assert.Null(await calls.OwnedGeneration(id, owner.Attempt, ct));
        Assert.Null(await second.Accept(next, token, ct));
        Assert.NotNull(await second.Accept(next, phone.StreamToken(next.Twilio.Key(id)), ct));
    }

    private static BlobServiceClient CreateBlobService()
    {
        var client = new BlobServiceClient(
            Required("PHONE_ASSISTANT_AZURITE_CONNECTION_STRING"),
            new BlobClientOptions(BlobClientOptions.ServiceVersion.V2023_11_03));
        return client.Uri.IsLoopback
            ? client
            : throw new InvalidOperationException("結合テストの Azurite 接続先にはループバック URL を指定してください。");
    }

    private static HttpClient CreateGatewayClient(Uri endpoint, X509Certificate2 emulatorCertificate)
    {
        var expectedHash = emulatorCertificate.GetCertHashString(HashAlgorithmName.SHA256);
        return new(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,

            // エミュレーターの自己署名証明書を、この接続先に限って指紋で照合します。
            ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
                request.RequestUri is { IsLoopback: true } uri &&
                Uri.Compare(uri, endpoint, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0 &&
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
                certificate?.GetCertHashString(HashAlgorithmName.SHA256) == expectedHash,
        });
    }

    private static async Task VerifyStorage(IRecords records, IAudioStore audio, Uri endpoint, CancellationToken ct)
    {
        var settings = new SettingsService(records, new SettingsTests.TestPublisher());
        var calls = new Calls(records, new PhoneOptions { BlobEndpoint = endpoint.AbsoluteUri });
        var writer = new RecordingWriter(calls, records, audio, NullLogger<RecordingWriter>.Instance);
        using var recovery = new RecordingRecovery(calls, records, audio, NullLogger<RecordingRecovery>.Instance);

        var published = await settings.Publish(Publication.Initial.Settings, "initial", ct);
        Assert.Equal(published.Id, (await settings.Current(ct)).Id);

        const string callId = "CA0123456789abcdef0123456789abcdef";
        var call = await calls.Start(callId, "+815000000101", published, ct);
        var segment = new AudioSegment(Guid.NewGuid().ToString("N"), call.Started, call.Started.AddMilliseconds(20));
        var capture = writer.Begin(call, segment.Id, published.Settings.SegmentSeconds);
        capture.Audio("caller", new(0, call.Started, FrameBuffer.Silence, "received"));
        capture.Transcript(new(segment.Id, "caller", call.Started, call.Started, "結合テストの発話"));
        capture.Complete();
        await capture.Completion.WaitAsync(ct);

        await calls.Update(callId, old => old with { Ended = segment.Ended, Segments = [segment], Status = "completed" }, ct);
        await recovery.Recover(callId, ct);

        List<CallRecord> history = [];
        await foreach (var record in calls.List(ct))
        {
            history.Add(record);
        }

        var recovered = Assert.Single(history);
        Assert.Equal(callId, recovered.Id);
        Assert.Equal(published.Id, recovered.PublicationId);
        Assert.Equal("completed", recovered.Status);
        Assert.True(recovered.RecordingReady);
        Assert.Equal("結合テストの発話", Assert.Single(recovered.Transcripts).Text);
        var transcriptKey = await audio.List(callId + "/transcripts/", ct).SingleAsync(ct);
        var json = await audio.Get(transcriptKey, ct);
        Assert.NotNull(json);
        Assert.Equal(recovered.Transcripts, System.Text.Json.JsonSerializer.Deserialize<Transcript[]>(json, DataJson.Options));
        var interval = Assert.Single(recovered.Segments);
        Assert.True(interval.Available);
        Assert.Null(await audio.Get(interval.PlaybackKey(callId), ct));
        await using var playback = await RecordingWave.Open(audio, recovered, interval, ct);
        Assert.NotNull(playback);
        var wav = new byte[playback.Length];
        await playback.ReadExactlyAsync(wav, ct);
        Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
        Assert.Equal(44 + (320 * 4), wav.Length);

        await calls.Start("NTdomestic", "050-0000-0101", published, ct);
        await calls.Start("NTinternational", "815000000101", published, ct);
        await calls.Start("NTother", "+8150000001012", published, ct);
        var admin = new Controllers.AdminController(settings, calls, audio);
        var page = (await admin.History(null, null, call.From, null, null, null, null, null, null, ct: ct)).Value;
        Assert.NotNull(page);
        Assert.Equal(3, page.Total);
        Assert.Equal(3, page.Items.Length);
        Assert.DoesNotContain(page.Items, item => item.Id == "NTother");
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"結合テストには環境変数 {name} が必要です。");
}
