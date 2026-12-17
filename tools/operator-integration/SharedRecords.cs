using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;

/// <summary>ローカルで二つのテストプロセスによる条件付き更新を再現します。本番用ストアには使用しません。</summary>
/// <param name="env">試験ごとに用意した共有ディレクトリ。</param>
internal sealed class SharedRecords(IWebHostEnvironment env) : IRecords
{
    private readonly DiskRepository disk = new(env);
    private readonly string gate = Path.Combine(env.ContentRootPath, "write.lock");

    /// <inheritdoc/>
    public Task<T?> Read<T>(string kind, string id, CancellationToken ct) => disk.Read<T>(kind, id, ct);

    /// <inheritdoc/>
    public async Task<T> Update<T>(string kind, string id, Func<T?, T> change, CancellationToken ct)
        where T : class
    {
        await using var handle = await Lock(ct);
        return await disk.Update(kind, id, change, ct);
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<T> List<T>(string kind, CancellationToken ct) => disk.List<T>(kind, ct);

    /// <inheritdoc/>
    public Task<AuditEntry[]> AuditPage(string before, CancellationToken ct) => disk.AuditPage(before, ct);

    /// <inheritdoc/>
    public async Task Delete(string kind, string id, CancellationToken ct)
    {
        await using var handle = await Lock(ct);
        await disk.Delete(kind, id, ct);
    }

    private async Task<FileStream> Lock(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(5, ct);
            }
        }
    }
}

/// <summary>公開設定の登録だけを行い、外部の AI へ接続しません。</summary>
internal sealed class OfflinePublisher : IAgentPublisher
{
    /// <inheritdoc/>
    public Task<string> Publish(Prompts prompts, CancellationToken ct) => Task.FromResult("test");
}
