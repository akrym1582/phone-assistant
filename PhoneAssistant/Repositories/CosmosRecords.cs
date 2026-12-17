using System.Net;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using PhoneAssistant.Models;

namespace PhoneAssistant.Repositories;

/// <summary>
/// 複数のアプリインスタンスが同じ通話を更新できる Cosmos DB ストアです。更新時に文書の版を照合して、別の変更を誤って上書きするのを防ぎます。
/// </summary>
/// <param name="container">文書種別をパーティションキーにする Cosmos DB コンテナー。</param>
public sealed class CosmosRecords(Container container) : IRecords
{
    private static readonly System.Diagnostics.Metrics.Meter Metrics = new("PhoneAssistant.Ntt");
    private static readonly System.Diagnostics.Metrics.Counter<double> Charge = Metrics.CreateCounter<double>("ntt.lease.ru");
    private static readonly System.Diagnostics.Metrics.Counter<long> Conflicts = Metrics.CreateCounter<long>("ntt.lease.conflicts");

    private static readonly System.Diagnostics.Metrics.Meter TwilioMetrics = new("PhoneAssistant.Twilio");
    private static readonly System.Diagnostics.Metrics.Counter<double> TwilioCharge = TwilioMetrics.CreateCounter<double>("twilio.lease.ru");
    private static readonly System.Diagnostics.Metrics.Counter<long> TwilioConflicts = TwilioMetrics.CreateCounter<long>("twilio.lease.conflicts");

    /// <inheritdoc/>
    public async Task<T?> Read<T>(string kind, string id, CancellationToken ct)
    {
        using var response = await container.ReadItemStreamAsync(id, new(kind), cancellationToken: ct);
        Measure(kind, response);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        response.EnsureSuccessStatusCode();
        return await Expand((await JsonSerializer.DeserializeAsync<CosmosDocument<T>>(response.Content, DataJson.Options, ct))!.Data, ct);
    }

    /// <inheritdoc/>
    public async Task<T> Update<T>(string kind, string id, Func<T?, T> change, CancellationToken ct)
        where T : class
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            using var read = await container.ReadItemStreamAsync(id, new(kind), cancellationToken: ct);
            Measure(kind, read);
            var exists = read.StatusCode != HttpStatusCode.NotFound;
            if (exists)
            {
                read.EnsureSuccessStatusCode();
            }

            var old = exists ? (await JsonSerializer.DeserializeAsync<CosmosDocument<T>>(read.Content, DataJson.Options, ct))!.Data : null;
            if (old != null)
            {
                old = await Expand(old, ct);
            }

            var value = change(old);
            if (ReferenceEquals(old, value))
            {
                return value;
            }

            var ttl = RecordLifetime.Ttl(value);
            var stored = value is CallRecord call ? (T)(object)await Split(call, ct) : value;
            using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new CosmosDocument<T>(id, kind, ttl, stored), DataJson.Options));
            using var written = exists
                ? await container.ReplaceItemStreamAsync(body, id, new(kind), new() { IfMatchEtag = read.Headers.ETag }, ct)
                : await container.CreateItemStreamAsync(body, new(kind), cancellationToken: ct);
            Measure(kind, written);
            if (written.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
            {
                await Task.Delay(10 * (attempt + 1), ct);
                continue;
            }

            written.EnsureSuccessStatusCode();
            return value;
        }

        throw new InvalidOperationException("Concurrent changes prevented saving the document.");
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<T> List<T>(string kind, CancellationToken ct) =>
        Query<T>(kind, new QueryDefinition("SELECT c.data FROM c"), ct);

    /// <inheritdoc/>
    public async Task<AuditEntry[]> AuditPage(string before, CancellationToken ct)
    {
        var query = new QueryDefinition("SELECT TOP 50 c.data FROM c WHERE c.id < @before ORDER BY c.id DESC")
            .WithParameter("@before", before);
        return await Query<AuditEntry>("audit", query, ct).ToArrayAsync(ct);
    }

    /// <inheritdoc/>
    public async Task Delete(string kind, string id, CancellationToken ct)
    {
        using var response = await container.DeleteItemStreamAsync(id, new(kind), cancellationToken: ct);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            response.EnsureSuccessStatusCode();
        }
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<CallRecord> Changed(DateTimeOffset since, CancellationToken ct) =>
        Query<CallRecord>(
            "call",
            new QueryDefinition("SELECT c.data FROM c WHERE c.data.updated >= @since")
                .WithParameter("@since", since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss")),
            ct);

    /// <inheritdoc/>
    public Task<T[]> Page<T>(string kind, string before, int size, CancellationToken ct)
    {
        var query = new QueryDefinition("SELECT TOP @size c.data FROM c WHERE c.id < @before ORDER BY c.id DESC")
            .WithParameter("@before", string.IsNullOrEmpty(before) ? "\uffff" : before)
            .WithParameter("@size", size);
        return Query<T>(kind, query, ct).ToArrayAsync(ct).AsTask();
    }

    /// <summary>種別パーティションの中でパラメーター付き条件を評価します。</summary>
    /// <typeparam name="T">保存モデル。</typeparam>
    /// <param name="kind">種別。</param>
    /// <param name="query">データを選択するクエリ。</param>
    /// <param name="ct">列挙の中断。</param>
    /// <returns>一致した文書。</returns>
    internal async IAsyncEnumerable<T> Query<T>(string kind, QueryDefinition query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var iterator = container.GetItemQueryStreamIterator(query, requestOptions: new() { PartitionKey = new(kind) });
        while (iterator.HasMoreResults)
        {
            using var response = await iterator.ReadNextAsync(ct);
            Measure(kind, response);
            response.EnsureSuccessStatusCode();
            using var json = await JsonDocument.ParseAsync(response.Content, cancellationToken: ct);
            foreach (var item in json.RootElement.GetProperty("Documents").EnumerateArray())
            {
                yield return await Expand(item.GetProperty("data").Deserialize<T>(DataJson.Options)!, ct);
            }
        }
    }

    private static void Measure(string kind, ResponseMessage response)
    {
        if (kind is "nttlease" or "twiliolease")
        {
            (kind == "nttlease" ? Charge : TwilioCharge).Add(response.Headers.RequestCharge);
            if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
            {
                (kind == "nttlease" ? Conflicts : TwilioConflicts).Add(1);
            }
        }
    }

    private async Task<CallRecord> Split(CallRecord call, CancellationToken ct)
    {
        const int size = 384 * 1024;
        if (call.Transcripts.Length < 300 && call.Transcripts.Sum(t => t.Text.Length) < 50000)
        {
            return call;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(call.Transcripts, DataJson.Options);
        if (bytes.Length < size)
        {
            return call;
        }

        // 競合した書き込みが別の版の文字起こしを壊さないよう、内容ごとに別のキーを使います。
        var keys = new List<string>();
        foreach (var block in bytes.Chunk(size))
        {
            var key = call.Id + "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(block));
            var doc = new CosmosDocument<byte[]>(key, "transcript", call.TimeToLive, block);
            using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(doc, DataJson.Options));
            using var result = await container.CreateItemStreamAsync(body, new("transcript"), cancellationToken: ct);
            if (result.StatusCode != HttpStatusCode.Conflict)
            {
                result.EnsureSuccessStatusCode();
            }

            keys.Add(key);
        }

        return call with { Transcripts = [], TranscriptParts = [.. keys] };
    }

    private async Task<T> Expand<T>(T item, CancellationToken ct)
    {
        if (item is not CallRecord { TranscriptParts: { } parts } call)
        {
            return item;
        }

        using var bytes = new MemoryStream();
        foreach (var key in parts)
        {
            var part = await Read<byte[]>("transcript", key, ct) ?? throw new InvalidDataException("文字起こしの一部が取得できません。");
            bytes.Write(part);
        }

        bytes.Position = 0;
        var lines = await JsonSerializer.DeserializeAsync<Transcript[]>(bytes, DataJson.Options, ct);
        return (T)(object)(call with { Transcripts = lines!, TranscriptParts = null });
    }
}
