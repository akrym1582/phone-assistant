using System.Text.Json;
using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>試験用の一時領域だけで案件登録と番号照合を検証します。</summary>
public sealed class CaseTests
{
    /// <summary>同じ依頼の再分析でも担当者の更新と版を維持し、古い画面や他部署からの更新を拒否します。</summary>
    /// <returns>案件作成から再分析までのタスク。</returns>
    [Fact]
    public async Task RetryPreservesAssignedCases()
    {
        using var files = new TestFiles();
        var records = files.Repository;
        var service = new CaseService(records);
        var ct = CancellationToken.None;
        var call = new CallRecord("test", "0312345678", DateTimeOffset.UtcNow, "test", "test");
        await records.Update<CallRecord>("call", call.Id, _ => call, ct);
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => service.Create("test", "callback", "連絡", "通常", null, ct)));
        var original = Assert.Single(await records.List<CaseRecord>("case", ct).ToArrayAsync(ct));
        var edit = new CaseEdit(original.Id, "test", "折り返し", "高", "対応中", "sales", "担当", null, "調査", 1);
        var saved = await service.Save(edit, "管理者", null, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.Save(edit, "管理者", null, ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.Save(edit with { Version = 2 }, "別部署", ["other"], ct));
        await service.Create("test", "callback", "自動再試行", "通常", null, ct);
        var actual = Assert.Single(await records.List<CaseRecord>("case", ct).ToArrayAsync(ct));
        Assert.Equal(saved.Title, actual.Title);
        Assert.Equal(2, actual.Version);
        Assert.Equal("担当", actual.Owner);
        Assert.Equal("調査", actual.History.Last().Note);
    }

    /// <summary>候補が重複しても発信者を確定せず、転送元や期間外の通話を数えません。</summary>
    /// <returns>同じ番号に登録された候補と再入電件数を確認するタスク。</returns>
    [Fact]
    public async Task RepeatUsesOnlyCallerWithinWindow()
    {
        using var files = new TestFiles();
        var records = files.Repository;
        var ct = CancellationToken.None;
        var service = new CaseService(records);
        var call = new CallRecord("a", "0312345678", DateTimeOffset.UtcNow, "test", "test") { ForwardedFrom = "+81399999999" };
        await records.Update<CallRecord>("call", "a", _ => call, ct);
        await records.Update<CallRecord>("call", "b", _ => call with { Id = "b", From = "81312345678" }, ct);
        await records.Update<CallRecord>("call", "c", _ => call with { Id = "c", Started = call.Started.AddDays(-2) }, ct);
        await records.Update<CallRecord>("call", "d", _ => call with { Id = "d", From = call.ForwardedFrom }, ct);
        foreach (var id in new[] { "1", "2" })
        {
            await records.Update<CustomerRecord>("customer", id, _ => new(id, "会社", "名前", "部署", ["+81312345678"], "記録", 1), ct);
        }

        var settings = await CenterSettings.Load(records, ct);
        var config = settings with { Features = ["repeat", "customers"] };
        var result = JsonSerializer.SerializeToElement(await service.Lookup(call, config, ct));
        Assert.Equal(2, result.GetProperty("count").GetInt32());
        Assert.Equal(2, result.GetProperty("matches").GetArrayLength());
        Assert.Null(CaseService.Phone("anonymous"));
    }
}
