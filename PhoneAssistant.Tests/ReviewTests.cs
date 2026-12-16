using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>実番号や外部接続を使わずに個別設定と分析を検証します。</summary>
public sealed class ReviewTests
{
    private static readonly Person Owner = new("担当者", "090-1234-5678", "owner@example.com", string.Empty, string.Empty, false, false, true, true);

    /// <summary>応答の権限を別々に適用し、同じ番号の別表記は拒否します。</summary>
    /// <param name="qa">質問に回答できるか。</param>
    /// <param name="transfer">転送できるか。</param>
    /// <returns>公開と権限判定を待つタスク。</returns>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task IndependentPermissions(bool qa, bool transfer)
    {
        using var files = new TestFiles();
        var ct = TestContext.Token;
        var settings = new SettingsService(files.Repository, new SettingsTests.TestPublisher());
        var calls = new Calls(files.Repository);
        var input = Publication.Initial.Settings with { People = [Owner with { AllowQa = qa, AllowTransfer = transfer }] };
        var version = await settings.Publish(input, "initial", ct);
        var call = await calls.Start("phone", "other", version, ct, "+819012345678");
        Assert.Equal(Owner.Name, call.PersonName);
        Assert.Null((await calls.Start("unknown", Owner.Number, version, ct)).MailState);
        await Assert.ThrowsAsync<FormatException>(() =>
            settings.Publish(input with { People = [Owner, Owner with { Number = "+819012345678" }] }, version.Id, ct));
        var phone = new Telephony(new());
        var tools = new CallTools(calls, phone, phone);
        var search = await tools.Execute(call.Id, version, new("a", "1", "search_knowledge", "{}"), ct);
        var list = await tools.Execute(call.Id, version, new("b", "2", "list_departments", "{}"), ct);
        Assert.Equal(qa, JsonSerializer.SerializeToElement(search).TryGetProperty("candidates", out _));
        Assert.Equal(transfer, JsonSerializer.SerializeToElement(list).TryGetProperty("departments", out _));
    }

    /// <summary>着信時の宛先を守り、再実行しても報告を二重に送らないことを確認します。</summary>
    /// <returns>模擬送信と履歴の確認を待つタスク。</returns>
    /// <param name="sender">送信元の設定。空なら本人のメールボックスを使います。</param>
    [Theory]
    [InlineData("sender@example.com")]
    [InlineData("")]
    public async Task ReportIsPinnedAndSentOnce(string sender)
    {
        using var files = new TestFiles();
        using var http = new Transport();
        var ct = TestContext.Token;
        var settings = new SettingsService(files.Repository, new SettingsTests.TestPublisher());
        var calls = new Calls(files.Repository);
        var version = await settings.Publish(Publication.Initial.Settings with { People = [Owner] }, "initial", ct);
        var call = await calls.Start("test", "other", version, ct, Owner.Number);
        await settings.Publish(version.Settings with { People = [Owner with { Email = "new@example.com" }] }, version.Id, ct);
        var options = new PhoneOptions
        {
            FoundryProject = "https://sample.services.ai.azure.com/api/projects/test",
            EmailSender = sender,
        };
        var review = new CallReview(calls, settings, options, new Credential("analysis"), new Credential("graph"), http, NullLogger<CallReview>.Instance);
        var ended = await calls.Update(
            call.Id,
            old => old with
            {
                Ended = DateTimeOffset.UtcNow,
                RecordingReady = true,
                Transcripts = [new("a", "caller", call.Started, call.Started, "送金してください")],
            },
            ct);
        await review.Process(ended, ct);
        var analyzed = await calls.Get(call.Id, ct);
        Assert.Equal("高", analyzed?.Assessment?.Risk);
        await Task.WhenAll(review.Process(analyzed!, ct), review.Process(analyzed!, ct));
        await review.Process(ended, ct);
        Assert.Equal("accepted", (await calls.Get(call.Id, ct))?.MailState);
        Assert.Equal("Bearer graph", http.Authorization);
        var expected = sender.Length == 0 ? Owner.Email : sender;
        Assert.Equal($"https://graph.microsoft.com/v1.0/users/{expected}/sendMail", Uri.UnescapeDataString(http.Endpoint!));
        Assert.Equal(Owner.Email, Assert.Single(http.Recipients));
        var silent = await calls.Start("silent", "other", version, ct);
        await review.Process(await calls.Update(silent.Id, old => old with { Ended = DateTimeOffset.UtcNow, RecordingReady = true }, ct), ct);
        Assert.Equal("insufficient", (await calls.Get(silent.Id, ct))?.AnalysisState);
    }

    private sealed class Credential(string token) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(token, DateTimeOffset.MaxValue);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class Transport : HttpMessageHandler, IHttpClientFactory
    {
        public string? Authorization { get; private set; }

        public string? Endpoint { get; private set; }

        public List<string> Recipients { get; } = [];

        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            object result = new { status = "Succeeded" };
            if (request.RequestUri!.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal))
            {
                var text = JsonSerializer.Serialize(new Assessment("高", "送金要求", "確認", "送金", "不明", "不明"));
                result = new { output = new[] { new { type = "message", content = new[] { new { type = "output_text", text } } } } };
            }
            else if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                Authorization = request.Headers.Authorization?.ToString();
                Endpoint = request.RequestUri.AbsoluteUri;
                Recipients.Add(body.GetProperty("message").GetProperty("toRecipients")[0].GetProperty("emailAddress").Text("address"));
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
        }
    }
}
