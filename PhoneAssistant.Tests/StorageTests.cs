using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>
/// 本番用ストアの境界を検証します。Cosmos の応答と Blob の HTTP サービスを代替し、実データを使わずに保存処理を通します。
/// </summary>
public sealed class StorageTests
{
    /// <summary>
    /// ETag の競合後は最新の文書を再取得し、他の書き込みを保ったまま変更を適用することを確認します。
    /// </summary>
    /// <returns>条件付き更新の再試行を検証するタスク。</returns>
    [Fact]
    public async Task CosmosRetriesWithLatestValueAndEtagAfterConflict()
    {
        const string id = "example";
        const string kind = "settings";
        var partition = new PartitionKey(kind);
        var sdk = new Mock<Container>(MockBehavior.Strict);
        sdk.SetupSequence(c => c.ReadItemStreamAsync(id, partition, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Document(1, "\"initial\""))
            .ReturnsAsync(Document(10, "\"changed\""));
        List<(string Etag, int Value)> replacements = [];
        sdk.Setup(c => c.ReplaceItemStreamAsync(
                It.IsAny<Stream>(),
                id,
                partition,
                It.IsAny<ItemRequestOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((Stream body, string _, PartitionKey _, ItemRequestOptions options, CancellationToken _) =>
            {
                using var document = JsonDocument.Parse(body);
                replacements.Add((options.IfMatchEtag, document.RootElement.GetProperty("data").GetProperty("value").GetInt32()));
                var result = replacements.Count == 1 ? HttpStatusCode.PreconditionFailed : HttpStatusCode.OK;
                return Task.FromResult(new ResponseMessage(result));
            });

        var repo = new CosmosRecords(sdk.Object);
        var updated = await repo.Update<Counter>(kind, id, current => new((current?.Value ?? 0) + 1), TestContext.Token);
        Assert.Equal(11, updated.Value);
        Assert.Equal([("\"initial\"", 2), ("\"changed\"", 11)], replacements);

        static ResponseMessage Document(int value, string etag)
        {
            var content = JsonSerializer.SerializeToUtf8Bytes(new { data = new { value } });
            var response = new ResponseMessage(HttpStatusCode.OK) { Content = new MemoryStream(content) };
            response.Headers.Add("etag", etag);
            return response;
        }
    }

    /// <summary>
    /// Blob SDK で音声を書き込み、読み出した後に、期限処理が対象通話のファイルだけを削除することを確認します。
    /// </summary>
    /// <returns>録音の保存、取得、期限切れの削除を検証するタスク。</returns>
    [Fact]
    public async Task BlobRoundTripAndRetentionDeleteOnlyExpiredCalls()
    {
        using var files = new TestFiles();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var http = new HttpClient(new BlobTransport());
        using var transport = new HttpClientTransport(http);
        var client = new BlobContainerClient(
            new Uri("https://storage.example.test/recordings"),
            new BlobClientOptions { Transport = transport });
        var audio = new BlobAudio(client);
        var store = files.Repository;
        var calls = new Calls(store);
        const string expired = "CA00000000000000000000000000000001";
        const string current = "CA00000000000000000000000000000002";
        var expiredFile = expired + "/segment/playback.wav";
        var currentFile = current + "/segment/playback.wav";
        var bytes = "RIFF-awarded-audio"u8.ToArray();
        await audio.Put(expiredFile, bytes, ct);
        await audio.Put(currentFile, bytes, ct);
        Assert.Equal(bytes, await audio.Get(expiredFile, ct));

        var now = DateTimeOffset.UtcNow;
        await store.Update<CallRecord>("call", expired, _ => new(expired, "test", now.AddDays(-31), "initial", "initial"), ct);
        await store.Update<RecordingWriter.Expiry>("expiry", expired, _ => new(expired, now.AddSeconds(-1)), ct);
        await store.Update<RecordingWriter.Expiry>("expiry", current, _ => new(current, now.AddDays(30)), ct);
        using var worker = new RecordingRecovery(calls, store, audio, NullLogger<RecordingRecovery>.Instance);
        await worker.StartAsync(ct);
        try
        {
            while (await store.Read<RecordingWriter.Expiry>("expiry", expired, ct) is not null)
            {
                await Task.Delay(50, ct);
            }

            Assert.Null(await audio.Get(expiredFile, ct));
            Assert.Null(await calls.Get(expired, ct));
            Assert.Equal(bytes, await audio.Get(currentFile, ct));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private sealed record Counter(int Value);

    private sealed class BlobTransport : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> blobs = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var key = Uri.UnescapeDataString(uri.AbsolutePath["/recordings".Length..].TrimStart('/'));
            if (request.Method == HttpMethod.Put)
            {
                blobs[key] = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                return new(HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Delete)
            {
                return blobs.Remove(key) ? new(HttpStatusCode.Accepted) : Missing();
            }

            if (request.Method == HttpMethod.Get && uri.Query.Contains("comp=list", StringComparison.Ordinal))
            {
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
                var prefix = query["prefix"].ToString();
                var names = blobs.Keys.Where(name => name.StartsWith(prefix, StringComparison.Ordinal));
                var body = new XElement(
                    "EnumerationResults",
                    new XElement("Prefix", prefix),
                    new XElement("Blobs", names.Select(name => new XElement("Blob", new XElement("Name", name)))),
                    new XElement("NextMarker"));
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(body.ToString(), System.Text.Encoding.UTF8, "application/xml"),
                };
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            if (!blobs.TryGetValue(key, out var data))
            {
                return Missing();
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            response.Headers.Add("x-ms-blob-type", "BlockBlob");
            response.Content.Headers.LastModified = DateTimeOffset.UtcNow;
            return response;
        }

        private static HttpResponseMessage Missing()
        {
            var response = new HttpResponseMessage(HttpStatusCode.NotFound);
            response.Headers.Add("x-ms-error-code", "BlobNotFound");
            return response;
        }
    }
}
