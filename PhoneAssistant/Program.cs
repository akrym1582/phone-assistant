using System.Net;
using System.Security.Claims;
using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Azure.Cosmos;
using Microsoft.IdentityModel.Tokens;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;

ConversationScenario? scenario;
try
{
    scenario = ConversationScenario.Load(args);
}
catch (Exception error)
{
    Console.Error.WriteLine($"シナリオを読み込めません。{error.Message}");
    Environment.ExitCode = 1;
    return;
}

var builder = WebApplication.CreateBuilder(args);
var options = builder.Configuration.GetSection("Phone").Get<PhoneOptions>() ?? new();
TransferMetrics.IncludeIds = options.TransferTraceIds;
if (scenario is null && options.DistributedReceptionEnabled && string.IsNullOrWhiteSpace(options.CosmosEndpoint))
{
    throw new InvalidOperationException("分散受電には共有する Cosmos DB が必要です。");
}

var entraConfigured = options.EntraTenantId.Length > 0 && options.EntraClientId.Length > 0 && options.EntraClientSecret.Length > 0;
if (!string.IsNullOrWhiteSpace(options.AzureOpenAIEndpoint))
{
    _ = AzureInference.Endpoint(options);
}
else if (!string.IsNullOrWhiteSpace(options.AzureOpenAIApiKey))
{
    throw new InvalidOperationException("キー認証には Phone:AzureOpenAIEndpoint を指定してください。");
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<NttRecovery>();
builder.Services.AddSingleton<TwilioRecovery>();
builder.Services.AddSingleton(options);
var identity = string.IsNullOrWhiteSpace(options.ManagedIdentityClientId)
    ? ManagedIdentityId.SystemAssigned
    : ManagedIdentityId.FromUserAssignedClientId(Guid.Parse(options.ManagedIdentityClientId).ToString());
builder.Services.AddSingleton<TokenCredential>(_ => builder.Environment.IsDevelopment() && string.IsNullOrWhiteSpace(options.ManagedIdentityClientId)
    ? new DefaultAzureCredential() : new ManagedIdentityCredential(identity));
builder.Services.AddKeyedSingleton<TokenCredential>("Graph", (_, _) => new ManagedIdentityCredential(identity));
builder.Services.AddHttpClient();
builder.Services.AddHttpClient("AzureOpenAI").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("Graph").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("OperatorSpeech").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("NttCpaas").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("Twilio").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddSingleton<DiskRepository>();
builder.Services.AddSingleton<IRecords>(sp => options.CosmosEndpoint.Length == 0
    ? sp.GetRequiredService<DiskRepository>()
    : new CosmosRecords(sp.GetRequiredService<CosmosClient>().GetDatabase(options.CosmosDatabase), sp.GetRequiredService<IAudioStore>()));
builder.Services.AddSingleton(sp => new CosmosClient(options.CosmosEndpoint, sp.GetRequiredService<TokenCredential>(), new()
{
    ConnectionMode = ConnectionMode.Gateway,
}));
builder.Services.AddSingleton<IAudioStore>(sp => options.BlobEndpoint.Length == 0
    ? sp.GetRequiredService<DiskRepository>()
    : new BlobAudio(new BlobServiceClient(new Uri(options.BlobEndpoint), sp.GetRequiredService<TokenCredential>())
        .GetBlobContainerClient(options.BlobContainer)));
builder.Services.AddSingleton<AzureLive>();
builder.Services.AddSingleton<ILiveConnection>(sp => sp.GetRequiredService<AzureLive>());
builder.Services.AddSingleton<IAgentPublisher>(sp => sp.GetRequiredService<AzureLive>());
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<Telephony>();
builder.Services.AddSingleton<NttCpaas>();
builder.Services.AddSingleton<TransferSignals>();
builder.Services.AddSingleton<NttTransfers>();
builder.Services.AddSingleton<ITwilioUpdates>(sp => sp.GetRequiredService<Telephony>());
builder.Services.AddSingleton<Calls>();
builder.Services.AddSingleton<CaseService>();
builder.Services.AddSignalR();
builder.Services.AddSingleton<OperatorRelay>();
builder.Services.AddSingleton<OperatorSignals>();
builder.Services.AddSingleton<KnowledgeProposals>();
builder.Services.AddSingleton<OperatorDesk>();
builder.Services.AddSingleton<OperatorLiveCaptions>();
builder.Services.AddSingleton<RecordingWriter>();
builder.Services.AddSingleton<RecordingRecovery>();
if (scenario is null)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<RecordingRecovery>());
    builder.Services.AddHostedService<OperatorTranscription>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OperatorSignals>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OperatorDesk>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<KnowledgeProposals>());
    builder.Services.AddHostedService<NttTransferWorker>();
    builder.Services.AddHostedService<MediaRecoveryWorker<NttRecovery>>();
    builder.Services.AddHostedService<MediaRecoveryWorker<TwilioRecovery>>();
    builder.Services.AddHostedService<CallReview>();
    builder.Services.AddHostedService<InsightsWorker>();
    builder.Services.AddHostedService<HandoffWorker>();
    builder.Services.AddHostedService<NotificationWorker>();
}
else
{
    options.TwilioAuthToken = string.Empty;
    options.NttCpaasApiKey = string.Empty;
    builder.Services.AddSingleton(scenario);
}

builder.Services.AddHostedService<ConsoleConversation>();
builder.Services.AddSingleton<CallProviders>();
builder.Services.AddTransient<CallTools>();
builder.Services.AddTransient<CallRelay>();
if (builder.Environment.IsDevelopment() && options.LaunchVite)
{
    builder.Services.AddHostedService<Vite>();
}

var auth = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(config =>
    {
        config.Cookie.Name = "phone-admin";
        config.Cookie.HttpOnly = true;
        config.Cookie.SameSite = SameSiteMode.Lax;
        config.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        config.Events.OnRedirectToLogin = ctx =>
        {
            if (entraConfigured && HttpMethods.IsGet(ctx.Request.Method) && !ctx.Request.Path.StartsWithSegments("/api") &&
                ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.Ordinal))
            {
                ctx.Response.Redirect("/auth/sign-in");
                return Task.CompletedTask;
            }

            ctx.Response.StatusCode = 401;
            return Task.CompletedTask;
        };
        config.Events.OnRedirectToAccessDenied = ctx =>
        {
            ctx.Response.StatusCode = 403;
            return Task.CompletedTask;
        };
    });
if (entraConfigured)
{
    auth.AddOpenIdConnect("Entra", config =>
    {
        config.Authority = $"https://login.microsoftonline.com/{options.EntraTenantId}/v2.0";
        config.ClientId = options.EntraClientId;
        config.ClientSecret = options.EntraClientSecret;
        config.ResponseType = "code";
        config.UsePkce = true;
        config.MapInboundClaims = false;
        config.TokenValidationParameters = new TokenValidationParameters { NameClaimType = "name", RoleClaimType = "roles" };
        config.Events.OnRedirectToIdentityProvider = ctx =>
        {
            if (Uri.TryCreate(options.PublicOrigin, UriKind.Absolute, out var origin))
            {
                ctx.ProtocolMessage.RedirectUri = new Uri(origin, config.CallbackPath.Value).AbsoluteUri;
            }

            return Task.CompletedTask;
        };
    });
}

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("View", p => p.RequireAuthenticatedUser().RequireRole("Phone.Viewer", "Phone.Editor"))
    .AddPolicy("Edit", p => p.RequireAuthenticatedUser().RequireRole("Phone.Editor"));

var app = builder.Build();
if (scenario == null && options.NttCpaasRecoveryEnabled && app.Services.GetRequiredService<NttCpaas>().Enabled &&
    (string.IsNullOrWhiteSpace(options.CosmosEndpoint) || string.IsNullOrWhiteSpace(options.BlobEndpoint)))
{
    throw new InvalidOperationException("NTT 音声の自動復旧には共有の Phone__CosmosEndpoint と Phone__BlobEndpoint を指定してください。自動復旧を使用しない場合は Phone__NttCpaasRecoveryEnabled=false を指定してください。");
}

app.UseWebSockets();
app.Use(async (context, next) =>
{
    if (scenario is not null && (context.Request.Path.StartsWithSegments("/twilio") || context.Request.Path.StartsWithSegments("/ntt")))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    if (context.Request.Path.StartsWithSegments("/operator") &&
        context.RequestServices.GetRequiredService<PhoneOptions>().ConsoleMode)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    if (context.Request.Path.StartsWithSegments("/operator") &&
        context.Request.Headers.ContainsKey("Origin") && !OperatorMedia.ValidOrigin(context.Request))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    await next(context);
});
app.UseAuthentication();
if (app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("Phone:LocalTestAdmin"))
{
    const string tenant = "11111111-1111-4111-8111-111111111111";
    const string user = "22222222-2222-4222-8222-222222222222";
    options.TestOperatorId = $"{tenant}/{user}";
    app.Logger.LogWarning("ローカルのテスト管理者が有効です。Phone__LocalTestAdmin=false で再起動すると通常の認証に戻ります。");
    app.Use(async (context, next) =>
    {
        var request = context.Request;
        var host = request.Host.Host;
        var localHost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));
        if (localHost && context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote) &&
            (!request.Headers.ContainsKey("Origin") || OperatorMedia.ValidOrigin(request)))
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Name, "テスト管理者"),
                    new Claim(ClaimTypes.Role, "Phone.Viewer"),
                    new Claim(ClaimTypes.Role, "Phone.Editor"),
                    new Claim("tid", tenant),
                    new Claim("oid", user),
                ],
                "LocalTestAdmin"));
        }

        await next(context);
    });
}

app.Use(AdminAudit.Record);
app.UseAuthorization();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
            context.Request.Headers["X-Phone-Admin"] != "1")
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
    }

    await next(context);
});
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapControllers();
OperatorMedia.Map(app);
app.MapGet("/report/{id}", (string id, HttpContext context) =>
{
    if (!CallProviders.IsCallId(id))
    {
        return Results.NotFound();
    }

    var location = "/#history/" + id;
    return context.User.Identity?.IsAuthenticated == true || !entraConfigured
        ? Results.Redirect(location)
        : Results.Challenge(new() { RedirectUri = location }, ["Entra"]);
}).ExcludeFromDescription();
app.MapGet("/auth/sign-in", () => entraConfigured
    ? Results.Challenge(new() { RedirectUri = "/" }, ["Entra"])
    : Results.Problem("Entra ID のアプリ登録を設定してください。", statusCode: 503)).ExcludeFromDescription();
app.MapPost("/auth/sign-out", (HttpRequest request) => request.Headers["X-Phone-Admin"] == "1"
    ? Results.SignOut(authenticationSchemes: [CookieAuthenticationDefaults.AuthenticationScheme])
    : Results.BadRequest()).ExcludeFromDescription();
var assets = Path.Combine(app.Environment.WebRootPath ?? "wwwroot", "assets");
if (Directory.Exists(assets))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        RequestPath = "/assets",
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(Path.GetFullPath(assets)),
    });
}

app.MapGet("/index.html", () => Results.Redirect("/")).AllowAnonymous().ExcludeFromDescription();
app.MapFallbackToFile("/", "index.html", new StaticFileOptions
{
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-store",
}).AllowAnonymous();
app.Run();

/// <summary>
/// ASP.NET Core の起動処理を統合テストから見つけるための型です。テストは実際のルーティングや認可設定を通し、必要な接続先だけを置き換えます。
/// </summary>
public partial class Program;
