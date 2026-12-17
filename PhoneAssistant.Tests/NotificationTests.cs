using System.Net;
using System.Security.Claims;
using Azure.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneAssistant.Controllers;
using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>監督者通知の二重配送と既読の混同を防ぎます。</summary>
public sealed class NotificationTests
{
    /// <summary>休日と夜間は未対応の経過時間から除きます。</summary>
    [Fact]
    public void BusinessTimeExcludesClosures()
    {
        var morning = new DateTimeOffset(2026, 1, 6, 9, 20, 0, TimeSpan.Zero);
        var publication = Publication.Initial with
        {
            AgentVersion = "test",
            Settings = Publication.Initial.Settings with
            {
                Hours = new([1, 2, 3, 4, 5], new(9, 0), new(17, 0), "UTC"),
                Closures = [new(new(2026, 1, 5), new(2026, 1, 5), string.Empty)],
            },
        };
        Assert.Equal(DateTimeOffset.MinValue, NotificationWorker.Cutoff(publication, morning.AddDays(-1), 30));
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 16, 50, 0, TimeSpan.Zero), NotificationWorker.Cutoff(publication, morning, 30));
    }

    /// <summary>再検知・再起動と同時実行でもメール送信は一度だけです。</summary>
    /// <param name="code">模擬送信結果。</param>
    /// <param name="state">次に表示する状態。</param>
    /// <returns>保存・再試行の確認。</returns>
    [Theory]
    [InlineData(HttpStatusCode.Accepted, "accepted")]
    [InlineData(HttpStatusCode.TooManyRequests, "pending")]
    [InlineData(HttpStatusCode.BadGateway, "unknown")]
    [InlineData(HttpStatusCode.Forbidden, "failed")]
    public async Task AlertIdempotency(HttpStatusCode code, string state)
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var ct = TestContext.Token;
        var config = (await CenterSettings.Load(store, ct)) with { Features = ["notifications", "escalation"], Supervisor = "user@example.test" };
        using var http = new Transport(code);
        using var worker = new NotificationWorker(store, null!, new(), new Credential(), http, NullLogger<NotificationWorker>.Instance);
        await NotificationWorker.Alert(store, config, "call1", ct);
        await NotificationWorker.Alert(store, config, "call1", ct);
        var item = Assert.Single(await store.List<NotificationRecord>("notification", ct).ToArrayAsync(ct));
        await Task.WhenAll(worker.Deliver(item, ct), worker.Deliver(item, ct));
        var saved = await store.Read<NotificationRecord>("notification", item.Id, ct);
        Assert.Equal(state, saved!.State);
        await worker.Deliver(saved, ct);
        Assert.Equal(1, http.Sends);
    }

    /// <summary>折り返しと期限超過の段階を区別し、担当者の既読は他の利用者に影響しません。</summary>
    /// <returns>既読操作と通知先の確認。</returns>
    [Fact]
    public async Task EscalateAndRead()
    {
        using var files = new TestFiles();
        var store = files.Repository;
        var ct = TestContext.Token;
        var initial = await CenterSettings.Load(store, ct);
        var config = initial with { Features = ["notifications", "escalation"], Supervisor = "owner@example.test", DepartmentEmails = new() { ["desk"] = "team@example.test" } };
        await store.Update<CenterSettings>("center", "settings", _ => config, ct);
        using var worker = new NotificationWorker(store, null!, new(), null!, null!, NullLogger<NotificationWorker>.Instance);
        var now = DateTimeOffset.UtcNow;
        var old = now.AddHours(-2);
        var item = new CaseRecord("c", "call", "callback", "折り返し", "通常", "未対応", "desk", "担当", null, old, old, old, 1, []);
        await worker.Evaluate(item, config, now, now.AddMinutes(-30), now.AddMinutes(-60), ct);
        var rows = await store.List<NotificationRecord>("notification", ct).ToArrayAsync(ct);
        Assert.Equal(4, rows.Length);
        Assert.Single(rows, n => n.Recipient == config.Supervisor);
        var controller = new NotificationController(store) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        controller.Request.Headers["X-Phone-Admin"] = "1";
        var tenant = new Claim("tid", Guid.NewGuid().ToString());
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([tenant, new Claim("oid", Guid.NewGuid().ToString())]));
        Assert.IsType<NoContentResult>(await controller.ReadNotification(rows[0].Id, ct));
        Assert.IsType<NoContentResult>(await controller.ReadNotification(rows[0].Id, ct));
        Assert.Equal(3, (await controller.Notifications(ct)).Value!.Unread);
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([tenant, new Claim("oid", Guid.NewGuid().ToString())]));
        Assert.Equal(4, (await controller.Notifications(ct)).Value!.Unread);
    }

    private sealed class Credential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("mock", DateTimeOffset.MaxValue);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class Transport(HttpStatusCode code) : HttpMessageHandler, IHttpClientFactory
    {
        public int Sends { get; private set; }

        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            return Task.FromResult(new HttpResponseMessage(code));
        }
    }
}
