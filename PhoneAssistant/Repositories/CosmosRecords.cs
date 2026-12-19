using System.Net;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using PhoneAssistant.Models;

namespace PhoneAssistant.Repositories;

/// <summary>
/// 複数のアプリインスタンスが同じ通話を更新できる Cosmos DB ストアです。更新時に文書の版を照合して、別の変更を誤って上書きするのを防ぎます。
/// </summary>
/// <param name="database">用途別のコンテナーを持つデータベース。</param>
/// <param name="audio">通話ごとの文字起こしを録音と同じ期限で保管するストア。</param>
public sealed class CosmosRecords(Database database, IAudioStore audio) : IRecords
{
    private static readonly System.Diagnostics.Metrics.Meter Metrics = new("PhoneAssistant.Ntt");
    private static readonly System.Diagnostics.Metrics.Counter<double> Charge = Metrics.CreateCounter<double>("ntt.lease.ru");
    private static readonly System.Diagnostics.Metrics.Counter<long> Conflicts = Metrics.CreateCounter<long>("ntt.lease.conflicts");

    private static readonly System.Diagnostics.Metrics.Meter TwilioMetrics = new("PhoneAssistant.Twilio");
    private static readonly System.Diagnostics.Metrics.Counter<double> TwilioCharge = TwilioMetrics.CreateCounter<double>("twilio.lease.ru");
    private static readonly System.Diagnostics.Metrics.Counter<long> TwilioConflicts = TwilioMetrics.CreateCounter<long>("twilio.lease.conflicts");

    /// <summary>エミュレーターでも本番と同じ保存先と履歴検索の索引を作成します。</summary>
    /// <param name="ct">作成の中断。</param>
    /// <returns>全コンテナーの準備を待つタスク。</returns>
    public async Task InitializeEmulator(CancellationToken ct)
    {
        foreach (var name in new[] { "calls", "settings", "knowledge", "customers", "cases" })
        {
            var properties = new ContainerProperties(name, "/kind") { DefaultTimeToLive = -1 };
            if (name == "calls")
            {
                properties.IndexingPolicy.CompositeIndexes.Add(
                [
                    new CompositePath { Path = "/data/started", Order = CompositePathSortOrder.Descending },
                    new CompositePath { Path = "/id", Order = CompositePathSortOrder.Descending },
                ]);
            }

            await database.CreateContainerIfNotExistsAsync(properties, cancellationToken: ct);
        }
    }

    /// <inheritdoc/>
    public async Task<T?> Read<T>(string kind, string id, CancellationToken ct)
    {
        var item = await ReadStored<T>(kind, id, ct);
        return item is null ? default : await Expand(item, ct);
    }

    /// <inheritdoc/>
    public async Task<T> Update<T>(string kind, string id, Func<T?, T> change, CancellationToken ct)
        where T : class
    {
        var container = ContainerFor(kind);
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
            var previous = old as CallRecord;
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
            var stored = value is CallRecord call ? (T)(object)await StoreTranscript(call, previous, old as CallRecord, ct) : value;
            using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new CosmosDocument<T>(id, kind, ttl, stored), DataJson.Options));
            using var written = exists
                ? await container.ReplaceItemStreamAsync(body, id, new(kind), new() { IfMatchEtag = read.Headers.ETag }, ct)
                : await container.CreateItemStreamAsync(body, new(kind), cancellationToken: ct);
            Measure(kind, written);
            if (written.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
            {
                await RemoveSuperseded(stored as CallRecord, previous, ct);
                await Task.Delay(10 * (attempt + 1), ct);
                continue;
            }

            written.EnsureSuccessStatusCode();
            await RemoveSuperseded(previous, stored as CallRecord, ct);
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
        using var response = await ContainerFor(kind).DeleteItemStreamAsync(id, new(kind), cancellationToken: ct);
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
        await foreach (var item in QueryStored<T>(kind, query, ct))
        {
            yield return await Expand(item, ct);
        }
    }

    /// <summary>履歴一覧や集計では文字起こしの Blob を取得せず、保存文書だけを返します。</summary>
    /// <typeparam name="T">保存モデル。</typeparam>
    /// <param name="kind">種別。</param>
    /// <param name="query">データを選択するクエリ。</param>
    /// <param name="ct">列挙の中断。</param>
    /// <returns>本文を復元する前の文書。</returns>
    internal async IAsyncEnumerable<T> QueryStored<T>(string kind, QueryDefinition query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var iterator = ContainerFor(kind).GetItemQueryStreamIterator(query, requestOptions: new() { PartitionKey = new(kind) });
        while (iterator.HasMoreResults)
        {
            using var response = await iterator.ReadNextAsync(ct);
            Measure(kind, response);
            response.EnsureSuccessStatusCode();
            using var json = await JsonDocument.ParseAsync(response.Content, cancellationToken: ct);
            foreach (var item in json.RootElement.GetProperty("Documents").EnumerateArray())
            {
                yield return item.GetProperty("data").Deserialize<T>(DataJson.Options)!;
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

    private static string TranscriptKey(string id, string version) => $"{id}/transcripts/{version}.json";

    private Container ContainerFor(string kind) => database.GetContainer(kind switch
    {
        "call" or "expiry" or "handoff" or "insight" or "insightJob" or "operatorLease" or "operatorPresence" or "operatorSlot"
            or "nttlease" or "nttjob" or "nttleg" or "twiliolease" => "calls",
        "publication" or "settings" or "center" or "audit" => "settings",
        "knowledge" or "proposalSource" or "proposalReview" => "knowledge",
        "customer" => "customers",
        "case" or "notification" => "cases",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "保存先が未定義の文書種別です。"),
    });

    private async Task<T?> ReadStored<T>(string kind, string id, CancellationToken ct)
    {
        using var response = await ContainerFor(kind).ReadItemStreamAsync(id, new(kind), cancellationToken: ct);
        Measure(kind, response);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        response.EnsureSuccessStatusCode();
        return (await JsonSerializer.DeserializeAsync<CosmosDocument<T>>(response.Content, DataJson.Options, ct))!.Data;
    }

    private async Task<CallRecord> StoreTranscript(CallRecord call, CallRecord? previous, CallRecord? expanded, CancellationToken ct)
    {
        if (call.Transcripts.Length == 0)
        {
            return call with { TranscriptVersion = null };
        }

        if (previous?.TranscriptVersion != null && expanded != null && call.Transcripts.SequenceEqual(expanded.Transcripts))
        {
            return call with { Transcripts = [], TranscriptVersion = previous.TranscriptVersion };
        }

        // ETag の競合で別の書き込みの本文を上書きしないよう、試行ごとに異なる名前を使います。
        var version = Guid.NewGuid().ToString("N");
        await audio.Put(TranscriptKey(call.Id, version), JsonSerializer.SerializeToUtf8Bytes(call.Transcripts, DataJson.Options), ct);
        return call with { Transcripts = [], TranscriptVersion = version };
    }

    private async Task RemoveSuperseded(CallRecord? obsolete, CallRecord? kept, CancellationToken ct)
    {
        if (obsolete?.TranscriptVersion is { } version && version != kept?.TranscriptVersion)
        {
            try
            {
                await audio.Delete(TranscriptKey(obsolete.Id, version), ct);
            }
            catch (Exception e) when (e is Azure.RequestFailedException or IOException or OperationCanceledException)
            {
                // 確定済みの更新を再実行させず、残ったファイルは通話の期限処理で削除します。
            }
        }
    }

    private async Task<T> Expand<T>(T item, CancellationToken ct)
    {
        if (item is not CallRecord call)
        {
            return item;
        }

        for (var attempt = 0; attempt < 12; attempt++)
        {
            if (call.TranscriptVersion is not { } version)
            {
                return (T)(object)call;
            }

            if (await audio.Get(TranscriptKey(call.Id, version), ct) is { } bytes)
            {
                var lines = JsonSerializer.Deserialize<Transcript[]>(bytes, DataJson.Options)
                    ?? throw new InvalidDataException("文字起こしの形式が不正です。");
                return (T)(object)(call with { Transcripts = lines, TranscriptVersion = null });
            }

            // 読み取り中に別の更新が旧版を削除した場合は、最新の参照を読み直します。
            var latest = await ReadStored<CallRecord>("call", call.Id, ct);
            if (latest == null || latest.TranscriptVersion == version)
            {
                break;
            }

            call = latest;
        }

        throw new InvalidDataException("文字起こしを取得できません。");
    }
}
