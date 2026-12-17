using System.Collections.Concurrent;
using System.Text.Json;
using PhoneAssistant.Models;

namespace PhoneAssistant.Repositories;

/// <summary>
/// Azure に接続せずに開発や統合テストを行うためのファイルストアです。同じプロセス内で文書の更新順を制御し、読者が書きかけのファイルを見ないようにします。
/// </summary>
/// <param name="env">ローカルの保存先をアプリの作業ディレクトリから決めるための環境情報。</param>
public sealed class DiskRepository(IWebHostEnvironment env) : IRecords, IAudioStore
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> locks = new();
    private readonly string root = Path.Combine(env.ContentRootPath, "App_Data");

    /// <inheritdoc/>
    public async Task<T?> Read<T>(string kind, string id, CancellationToken ct)
    {
        var data = await ReadFile(RecordPath(kind, id), ct);
        var value = data is null ? default : JsonSerializer.Deserialize<T>(data, DataJson.Options);
        return RecordLifetime.Expires(value) <= DateTimeOffset.UtcNow ? default : value;
    }

    /// <inheritdoc/>
    public async Task<T> Update<T>(string kind, string id, Func<T?, T> change, CancellationToken ct)
        where T : class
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

    /// <inheritdoc/>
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
                if (RecordLifetime.Expires(item) <= DateTimeOffset.UtcNow)
                {
                    var gate = locks.GetOrAdd(path, _ => new(1));
                    await gate.WaitAsync(ct);
                    try
                    {
                        if (await Read<T>(kind, Path.GetFileNameWithoutExtension(path), ct) is null)
                        {
                            File.Delete(path);
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }

                    continue;
                }

                yield return item;
            }
        }
    }

    /// <inheritdoc/>
    public async Task<AuditEntry[]> AuditPage(string before, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-AuditEntry.RetentionDays);
        List<AuditEntry> entries = [];
        await foreach (var entry in List<AuditEntry>("audit", ct))
        {
            if (entry.At <= cutoff)
            {
                await Delete("audit", entry.Id, ct);
            }
            else if (string.CompareOrdinal(entry.Id, before) < 0)
            {
                entries.Add(entry);
            }
        }

        return [.. entries.OrderByDescending(item => item.Id, StringComparer.Ordinal).Take(50)];
    }

    /// <inheritdoc/>
    public Task Delete(string kind, string id, CancellationToken ct)
    {
        File.Delete(RecordPath(kind, id));
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task Put(string key, byte[] data, CancellationToken ct) => WriteFile(Path.Combine(root, "audio", key), data, ct);

    /// <inheritdoc/>
    public Task<byte[]?> Get(string key, CancellationToken ct) => ReadFile(Path.Combine(root, "audio", key), ct);

    /// <inheritdoc/>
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

    /// <inheritdoc/>
    public Task Delete(string key, CancellationToken ct)
    {
        File.Delete(Path.Combine(root, "audio", key));
        return Task.CompletedTask;
    }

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

    private string RecordPath(string kind, string id)
    {
        if (id.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            throw new ArgumentException("文書 ID にパスは指定できません。", nameof(id));
        }

        return Path.Combine(root, "records", kind, id + ".json");
    }
}
