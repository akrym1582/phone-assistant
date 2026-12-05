using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

public sealed class SettingsTests
{
    [Theory]
    [InlineData("bad")]
    [InlineData("system: s\nrouting: r\nfallback: f")]
    [InlineData("system: s\nsystem: t\ngreeting: g\nrouting: r\nfallback: f")]
    [InlineData("system: [one, two]\ngreeting: g\nrouting: r\nfallback: f")]
    public void InvalidPromptsAreRejected(string yaml) => Assert.ThrowsAny<Exception>(() => SettingsService.ParsePrompts(yaml));

    [Theory]
    [InlineData("id,category,question,answer\n1,請求,質問,回答")]
    [InlineData("id,category,question,answer,keywords\n1,請求,質問,回答,例\n1,請求,質問,回答,例")]
    [InlineData("id,category,question,answer,keywords\n1,請求,質問,\"閉じていない,例")]
    [InlineData("id,category,question,answer,keywords\n,請求,質問,回答,例")]
    public void InvalidKnowledgeIsRejected(string csv) => Assert.ThrowsAny<Exception>(() => SettingsService.ParseKnowledge(csv));

    [Theory]
    [InlineData("ｸﾚｼﾞｯﾄｶｰﾄﾞ", true)]
    [InlineData("くれじっとかーどで支払えますか", true)]
    [InlineData("支払い", true)]
    [InlineData("アカウント削除", false)]
    [InlineData(" ", false)]
    public void CsvQuotesMultilineAndJapaneseSearch(string query, bool found)
    {
        var entries = SettingsService.ParseKnowledge("\uFEFFid,category,question,answer,keywords\r\nA,支払い,カードで支払えますか,\"はい、\"\"カード\"\"です。\r\n翌日反映されます。\",クレジットカード\r\n");
        Assert.Contains("\"カード\"です。\r\n翌日", Assert.Single(entries).Answer);
        Assert.Equal(found, SettingsService.Search(entries, query).Length > 0);
    }

    [Theory]
    [InlineData("2026-12-06T16:00:00+00:00", true)]
    [InlineData("2026-12-07T08:00:00+00:00", false)]
    [InlineData("2026-12-07T16:00:00+00:00", true)]
    [InlineData("2026-12-07T18:00:00+00:00", false)]
    public void OvernightHoursFollowTheOpeningDay(string utc, bool expected)
    {
        var hours = new OfficeHours([0, 1], new(23, 0), new(2, 0), "Asia/Tokyo");
        Assert.Equal(expected, SettingsService.IsOpen(hours, DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task PublicationFailureAndConcurrentUpdatesKeepLastPublishedVersion()
    {
        using var files = new TestFiles();
        var publisher = new TestPublisher();
        var service = new SettingsService(files.Repository, publisher);
        var input = Publication.Initial.Settings;
        var first = await service.Publish(input, "initial", TestContext.Token);
        publisher.Fail = true;
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.Publish(input with { PromptsYaml = input.PromptsYaml.Replace("丁寧", "簡潔") }, first.Id, TestContext.Token));
        Assert.Equal(first.Id, (await service.Current(TestContext.Token)).Id);
        await Assert.ThrowsAsync<PublicationConflict>(() => service.Publish(input, "initial", TestContext.Token));
        publisher.Fail = false;
        var second = await service.Publish(input with { KnowledgeCsv = input.KnowledgeCsv + "a,部署,質問,回答,用件\n" }, first.Id, TestContext.Token);
        Assert.Equal(first.AgentVersion, second.AgentVersion);
        Assert.NotEqual(first.KnowledgeVersion, second.KnowledgeVersion);
        Assert.Equal(first.Id, (await service.Get(first.Id, TestContext.Token)).Id);
    }

    internal sealed class TestPublisher : IAgentPublisher
    {
        public bool Fail { get; set; }

        public Task<string> Publish(Prompts prompts, CancellationToken ct) => Fail
            ? Task.FromException<string>(new HttpRequestException("Test failure"))
            : Task.FromResult("1");
    }
}

internal static class TestContext
{
    public static CancellationToken Token => CancellationToken.None;
}

internal sealed class TestFiles : IDisposable
{
    public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("phone-test-");
    public DiskRepository Repository => new(new TestEnvironment { ContentRootPath = Root.FullName });

    private int disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            Root.Delete(recursive: true);
        }
    }

    private sealed class TestEnvironment : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "";
        public string EnvironmentName { get; set; } = "";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
        public string WebRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = null!;
    }
}
