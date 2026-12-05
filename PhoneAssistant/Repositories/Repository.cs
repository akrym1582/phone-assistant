using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Azure.Cosmos;
using PhoneAssistant.Models;

namespace PhoneAssistant.Repositories;

public interface IRecords
{
    Task<T?> Read<T>(string kind, string id, CancellationToken ct);
    Task<T> Update<T>(string kind, string id, Func<T?, T> change, CancellationToken ct) where T : class;
    IAsyncEnumerable<T> List<T>(string kind, CancellationToken ct);
    Task Delete(string kind, string id, CancellationToken ct);
}

public interface IAudioStore
{
    Task Put(string key, byte[] data, CancellationToken ct);
    Task<byte[]?> Get(string key, CancellationToken ct);
    IAsyncEnumerable<string> List(string prefix, CancellationToken ct);
    Task Delete(string key, CancellationToken ct);
}

public sealed class DiskRepository(IWebHostEnvironment env) : IRecords, IAudioStore
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> locks = new();
    private readonly string root = Path.Combine(env.ContentRootPath, "App_Data");

    public async Task<T?> Read<T>(string kind, string id, CancellationToken ct)
    {
        var data = await ReadFile(RecordPath(kind, id), ct);
        return data is null ? default : JsonSerializer.Deserialize<T>(data, DataJson.Options);
    }

    public async Task<T> Update<T>(string kind, string id, Func<T?, T> change, CancellationToken ct) where T : class
    {
        var key = RecordPath(kind, id);
        var gate = locks.GetOrAdd(key, _ => new(1));
        await gate.WaitAsync(ct);
        try
        {
            var old = await Read<T>(kind, id, ct);
            var value = change(old);
            if (!ReferenceEquals(old, value))
            {
                await WriteFile(key, JsonSerializer.SerializeToUtf8Bytes(value, DataJson.Options), ct);
            }

            return value;
        }
        finally
        {
            gate.Release();
        }
    }

    public async IAsyncEnumerable<T> List<T>(string kind, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var directory = Path.Combine(root, "records", kind);
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (await ReadFile(path, ct) is { } data && JsonSerializer.Deserialize<T>(data, DataJson.Options) is { } item)
            {
                yield return item;
            }
        }
    }

    public Task Delete(string kind, string id, CancellationToken ct)
    {
        File.Delete(RecordPath(kind, id));
        return Task.CompletedTask;
    }

    public Task Put(string key, byte[] data, CancellationToken ct) => WriteFile(Path.Combine(root, "audio", key), data, ct);
    public Task<byte[]?> Get(string key, CancellationToken ct) => ReadFile(Path.Combine(root, "audio", key), ct);

    public async IAsyncEnumerable<string> List(string prefix, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        var path = Path.Combine(root, "audio");
        var directory = Path.Combine(path, prefix);
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if (!file.EndsWith(".tmp", StringComparison.Ordinal))
            {
                yield return Path.GetRelativePath(path, file);
            }
        }
    }

    public Task Delete(string key, CancellationToken ct)
    {
        File.Delete(Path.Combine(root, "audio", key));
        return Task.CompletedTask;
    }

    private string RecordPath(string kind, string id) => Path.Combine(root, "records", kind, id + ".json");

    private static async Task<byte[]?> ReadFile(string path, CancellationToken ct)
    {
        try
        {
            return await File.ReadAllBytesAsync(path, ct);
        }
        catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static async Task WriteFile(string path, byte[] data, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, data, ct);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}

public sealed class CosmosRecords(Container container) : IRecords
{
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

    public async Task<T> Update<T>(string kind, string id, Func<T?, T> change, CancellationToken ct) where T : class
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

public sealed class BlobAudio(BlobContainerClient container) : IAudioStore
{
    public Task Put(string key, byte[] data, CancellationToken ct) =>
        container.GetBlobClient(key).UploadAsync(BinaryData.FromBytes(data), overwrite: true, cancellationToken: ct);

    public async Task<byte[]?> Get(string key, CancellationToken ct)
    {
        try
        {
            var response = await container.GetBlobClient(key).DownloadContentAsync(ct);
            return response.Value.Content.ToArray();
        }
        catch (Azure.RequestFailedException e) when (e.Status == 404)
        {
            return null;
        }
    }

    public async IAsyncEnumerable<string> List(string prefix, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (BlobItem item in container.GetBlobsAsync(prefix: prefix, cancellationToken: ct))
        {
            yield return item.Name;
        }
    }

    public Task Delete(string key, CancellationToken ct) => container.DeleteBlobIfExistsAsync(key, cancellationToken: ct);
}

public static class DataJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web);
}
