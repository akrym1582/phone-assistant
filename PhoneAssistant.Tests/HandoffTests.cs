using System.Net;
using System.Net.Http.Json;
using Azure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <content>引き継ぎの閲覧範囲と、要約が応対を妨げない条件を検証します。</content>
public sealed partial class CallTests
{
    /// <summary>着信前は固定の見出しのみ、着信後は担当者と電話転送先の部署にだけ表示します。</summary>
    /// <param name="web">ブラウザー受電または電話番号への転送。</param>
    /// <returns>模擬した電話での引き継ぎ資料の照合。</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandoffRequiresActiveAssignment(bool web)
    {
        const string user = "00000000-0000-0000-0000-000000000002";
        const string other = "00000000-0000-0000-0000-000000000003";
        const string tenant = "00000000-0000-0000-0000-000000000001";
        const string number = "+81312345678";
        using var app = new PhoneFactory();
        var ct = TestContext.Token;
        var calls = app.Services.GetRequiredService<Calls>();
        var options = app.Services.GetRequiredService<PhoneOptions>();
        var input = Publication.Initial.Settings with
        {
            Departments = [new("sales", "営業", "見積もり", [], number, true, web, [$"{tenant}/{user}", $"{tenant}/{other}"])],
        };
        var settings = app.Services.GetRequiredService<SettingsService>();
        var published = await settings.Publish(input, "initial", ct);
        var call = await calls.Start(Id, "anonymous", published, ct);
        var now = DateTimeOffset.UtcNow;
        var transfer = new Transfer("attempt", "manual", "request", "sales", "営業", number, "田中様 09012345678 見積もり", now, "answered", Answered: now, OperatorId: web ? $"{tenant}/{user}" : null) { WebIdentity = web ? "optest" : null };
        Assert.Equal("見積もり", HandoffBrief.Headline(transfer.Purpose));
        Assert.Equal("担当者へのご相談", HandoffBrief.Headline("田中様 09012345678"));
        await calls.Update(
            call.Id,
            old => old with
            {
                Status = web ? "web_connected" : "human_connected",
                Transfers = [transfer],
                Transcripts = [new("t", "caller", now, now, "見積希望"), new("t", "caller", now.AddSeconds(1), now.AddSeconds(1), "転送後の発話")],
            },
            ct);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Phone.Viewer");
        client.DefaultRequestHeaders.Add("X-Test-User", user);
        var path = "/api/operator/handoffs" + (web ? "?attempt=attempt" : string.Empty);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(path, ct)).StatusCode);
        options.HandoffEnabled = true;
        var brief = Assert.Single((await client.GetFromJsonAsync<HandoffBrief[]>(path, ct))!);
        Assert.Equal("見積希望", Assert.Single(brief.Sources).Text);
        Assert.False(brief.Analyzed);
        client.DefaultRequestHeaders.Remove("X-Test-User");
        client.DefaultRequestHeaders.Add("X-Test-User", other);
        var second = await client.GetFromJsonAsync<HandoffBrief[]>(path, ct);
        Assert.Equal(!web, second!.Length == 1);
        client.DefaultRequestHeaders.Remove("X-Test-User");
        client.DefaultRequestHeaders.Add("X-Test-User", user);
        await calls.Update(Id, old => old with { Ended = DateTimeOffset.UtcNow }, ct);
        Assert.Empty((await client.GetFromJsonAsync<HandoffBrief[]>(path, ct))!);
    }

    /// <summary>推論結果の範囲と話者を確認し、原文が後から訂正された場合は古い選択結果を表示しません。</summary>
    /// <returns>外部接続を行わず、保存内容と引き継ぎの照合を待つタスク。</returns>
    [Fact]
    public async Task HandoffRejectsStaleOrInvalidSources()
    {
        using var files = new TestFiles();
        var records = files.Repository;
        var calls = new Calls(records);
        var ct = TestContext.Token;
        var now = DateTimeOffset.UtcNow;
        var department = DepartmentSettings().Departments[0];
        var transfer = new Transfer("attempt", "d", "req", department.Id, department.Name, department.Number, "見積依頼", now, "dialing");
        await calls.Start(Id, "anonymous", Publication.Initial, ct);
        var call = await calls.Update(
            Id,
            old => old with
            {
                Transfers = [transfer],
                Transcripts = [new("t", "assistant", now, now, "承知しました"), new("t", "caller", now, now, "訂正します")],
            },
            ct);
        var options = new PhoneOptions { ResponsesModel = "analysis", AzureOpenAIEndpoint = "https://example.test/openai/v1/", AzureOpenAIApiKey = "dummy" };
        using var handler = new HandoffHandler();
        using var worker = new HandoffWorker(calls, records, options, new ManagedIdentityCredential(), handler, NullLogger<HandoffWorker>.Instance);
        await Task.WhenAll(worker.Analyze(call, ct), worker.Analyze(call, ct));
        Assert.Equal(1, handler.Count);
        var stored = await records.Read<HandoffSummary>("handoff", transfer.Id, ct);
        var brief = HandoffBrief.Create(call, transfer, department, stored);
        Assert.True(brief.Analyzed);
        Assert.Equal(1, Assert.Single(brief.Corrections));
        Assert.Equal(0, Assert.Single(brief.Guidance));
        Assert.Empty(brief.Pending);
        var changed = HandoffBrief.Create(call with { Transcripts = [call.Transcripts[0]] }, transfer, department, stored);
        Assert.False(changed.Analyzed);
        Assert.Empty(changed.Corrections);
    }

    private sealed class HandoffHandler : HttpMessageHandler, IHttpClientFactory
    {
        public int Count { get; private set; }

        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            const string text = """{"corrections":[-3,0,1,10],"guidance":[0,1],"pending":[99]}""";
            var output = new[] { new { type = "message", content = new[] { new { type = "output_text", text } } } };
            return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new { output }) });
        }
    }
}
