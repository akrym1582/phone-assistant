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
    /// <inheritdoc/>
    public async Task<T?> Read<T>(string kind, string id, CancellationToken ct)
    {
        using var response = await container.ReadItemStreamAsync(id, new(kind), cancellationToken: ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        response.EnsureSuccessStatusCode();
        return (await JsonSerializer.DeserializeAsync<Document<T>>(response.Content, DataJson.Options, ct))!.Data;
    }

    /// <inheritdoc/>
    public async Task<T> Update<T>(string kind, string id, Func<T?, T> change, CancellationToken ct)
        where T : class
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            using var read = await container.ReadItemStreamAsync(id, new(kind), cancellationToken: ct);
            var exists = read.StatusCode != HttpStatusCode.NotFound;
            if (exists)
            {
                read.EnsureSuccessStatusCode();
            }

            var old = exists ? (await JsonSerializer.DeserializeAsync<Document<T>>(read.Content, DataJson.Options, ct))!.Data : null;
            var value = change(old);
            if (ReferenceEquals(old, value))
            {
                return value;
            }

            var ttl = value is CallRecord call ? call.TimeToLive : -1;
            using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new Document<T>(id, kind, ttl, value), DataJson.Options));
            using var written = exists
                ? await container.ReplaceItemStreamAsync(body, id, new(kind), new() { IfMatchEtag = read.Headers.ETag }, ct)
                : await container.CreateItemStreamAsync(body, new(kind), cancellationToken: ct);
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
    public async IAsyncEnumerable<T> List<T>(string kind, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var iterator = container.GetItemQueryStreamIterator(
            new QueryDefinition("SELECT c.data FROM c"), requestOptions: new() { PartitionKey = new(kind) });
        while (iterator.HasMoreResults)
        {
            using var response = await iterator.ReadNextAsync(ct);
            response.EnsureSuccessStatusCode();
            using var json = await JsonDocument.ParseAsync(response.Content, cancellationToken: ct);
            foreach (var item in json.RootElement.GetProperty("Documents").EnumerateArray())
            {
                yield return item.GetProperty("data").Deserialize<T>(DataJson.Options)!;
            }
        }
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

    private sealed record Document<T>(string Id, string Kind, int Ttl, T Data);
}
