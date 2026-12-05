using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace PhoneAssistant.Repositories;

/// <summary>
/// Azure Blob Storage を、録音の復元に必要な名前付きファイルの保管先として使います。利用者にはストレージ URL を直接渡しません。
/// </summary>
/// <param name="container">アプリの資格情報でアクセスする非公開 Blob コンテナー。</param>
public sealed class BlobAudio(BlobContainerClient container) : IAudioStore
{
    /// <inheritdoc/>
    public Task Put(string key, byte[] data, CancellationToken ct) =>
        container.GetBlobClient(key).UploadAsync(BinaryData.FromBytes(data), overwrite: true, cancellationToken: ct);

    /// <inheritdoc/>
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

    /// <inheritdoc/>
    public async IAsyncEnumerable<string> List(string prefix, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (BlobItem item in container.GetBlobsAsync(prefix: prefix, cancellationToken: ct))
        {
            yield return item.Name;
        }
    }

    /// <inheritdoc/>
    public Task Delete(string key, CancellationToken ct) => container.DeleteBlobIfExistsAsync(key, cancellationToken: ct);
}
