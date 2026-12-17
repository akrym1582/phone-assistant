using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Azure.Core;
using Azure.Storage.Blobs;
using Microsoft.Azure.Cosmos;
using PhoneAssistant.Controllers;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;

var port = int.Parse(Required("PHONE_DEMO_APP_PORT"), System.Globalization.CultureInfo.InvariantCulture);
var blobPort = int.Parse(Required("PHONE_DEMO_BLOB_PORT"), System.Globalization.CultureInfo.InvariantCulture);
var workDirectory = Required("PHONE_DEMO_WORK_DIRECTORY");
var origin = $"http://127.0.0.1:{port}";
const string account = "AC00000000000000000000000000000001";
const string token = "local-fixture-not-a-real-twilio-token";
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    ContentRootPath = workDirectory,
    WebRootPath = Required("PHONE_DEMO_WEB_ROOT"),
});
builder.WebHost.UseUrls(origin);

builder.Services.AddSignalR();
builder.Services.AddSingleton<OperatorDesk>();
builder.Services.AddSingleton<TokenCredential, DemoSpeechCredential>();
builder.Services.AddSingleton<OperatorLiveCaptions>();
builder.Services.AddControllers().AddApplicationPart(typeof(AdminController).Assembly);
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("View", p => p.RequireAuthenticatedUser().RequireRole("Phone.Viewer", "Phone.Editor"))
    .AddPolicy("Edit", p => p.RequireAuthenticatedUser().RequireRole("Phone.Editor"));
builder.Services.AddSingleton(new PhoneOptions
{
    PublicOrigin = "https://phone-fixture.example.test",
    TwilioAccountSid = account,
    TwilioAuthToken = token,
    TwilioNumber = "+815000000100",
});
builder.Services.AddHttpClient();
builder.Services.AddSingleton<Telephony>();
builder.Services.AddSingleton<NttCpaas>();
builder.Services.AddSingleton<TransferSignals>();
builder.Services.AddSingleton<KnowledgeProposals>();
builder.Services.AddSingleton<NttTransfers>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<NttRecovery>();
builder.Services.AddSingleton<TwilioRecovery>();
builder.Services.AddSingleton<ITwilioUpdates, DemoTwilio>();
builder.Services.AddSingleton<ILiveConnection, DemoAzureLive>();
builder.Services.AddTransient<CallRelay>();
builder.Services.AddSingleton<CallProviders>();
builder.Services.AddTransient<CallTools>();
builder.Services.AddSingleton<Calls>();
builder.Services.AddSingleton<CaseService>();
builder.Services.AddSingleton<RecordingWriter>();
builder.Services.AddSingleton<RecordingRecovery>();
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<IAgentPublisher, DemoPublisher>();
var blobKey = File.ReadAllText(Path.Combine(workDirectory, "azurite.key")).Trim();
var blobConnection = $"DefaultEndpointsProtocol=http;AccountName=phonefixture;AccountKey={blobKey};BlobEndpoint=http://127.0.0.1:{blobPort}/phonefixture;";
var blobs = new BlobServiceClient(blobConnection, new BlobClientOptions(BlobClientOptions.ServiceVersion.V2023_11_03))
    .GetBlobContainerClient("recordings");
await blobs.CreateIfNotExistsAsync();
builder.Services.AddSingleton<IAudioStore>(new BlobAudio(blobs));

if (Environment.GetEnvironmentVariable("PHONE_DEMO_COSMOS_PORT") is { Length: > 0 } cosmosPortText)
{
    var cosmosPort = int.Parse(cosmosPortText, System.Globalization.CultureInfo.InvariantCulture);
    using var certificate = X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(workDirectory, "cosmos.pem")));
    var pinned = certificate.GetCertHashString(HashAlgorithmName.SHA256);
    var cosmos = new CosmosClient(
        $"https://localhost:{cosmosPort}/",
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(64)),
        new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            LimitToEndpoint = true,
            RequestTimeout = TimeSpan.FromSeconds(15),
            HttpClientFactory = () => new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (request, cert, _, _) =>
                    request.RequestUri is { Host: "localhost" } uri && uri.Port == cosmosPort &&
                    cert?.GetCertHashString(HashAlgorithmName.SHA256) == pinned,
                UseProxy = false,
            }),
        });
    var database = await cosmos.CreateDatabaseIfNotExistsAsync("phone-demo");
    var container = await database.Database.CreateContainerIfNotExistsAsync(new ContainerProperties("records", "/kind"));
    builder.Services.AddSingleton(cosmos);
    builder.Services.AddSingleton<IRecords>(new CosmosRecords(container.Container));
    Console.WriteLine("Fixture storage: Cosmos DB Emulator + Azurite");
}
else
{
    builder.Services.AddSingleton<IRecords, DiskRepository>();
    Console.WriteLine("Fixture storage: DiskRepository + Azurite");
}

var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [new(ClaimTypes.Name, "デモ管理者"), new(ClaimTypes.Role, "Phone.Editor")], "LocalScreenshotFixture"));
    await next(context);
});
app.UseWebSockets();
app.UseAuthorization();
app.UseStaticFiles();
app.MapControllers();
app.MapFallbackToFile("index.html");

var settings = app.Services.GetRequiredService<SettingsService>();
var calls = app.Services.GetRequiredService<Calls>();
var records = app.Services.GetRequiredService<IRecords>();
var recorder = app.Services.GetRequiredService<RecordingWriter>();
var recovery = app.Services.GetRequiredService<RecordingRecovery>();
var ct = CancellationToken.None;
var now = DateTimeOffset.UtcNow;
var publication = await settings.Current(ct);
if (publication.Id == "initial")
{
    publication = await settings.Publish(Publication.Initial.Settings with
    {
        KnowledgeCsv = "id,category,question,answer,keywords\nK-001,受付,受付時間を教えてください,平日9時から17時までです。,営業時間\nK-002,請求,請求書を再発行したい,経理担当へおつなぎできます。,再発行",
        Departments =
        [
            new("sales", "営業", "お見積もり、新規のご相談、製品やサービスに関するお問い合わせを担当します。", ["見積もりを依頼したい", "サービスの契約について聞きたい"], "+815000000201", true),
            new("billing", "経理", "請求書の発行・再発行と、お支払いに関するお問い合わせを担当します。", ["請求書を再発行したい", "振込先を確認したい"], "+815000000202", true),
            new("office", "総務", "在職証明や社内手続きに関するお問い合わせを担当します。", ["証明書の発行について"], "+815000000203", false),
        ],
        Hours = new([1, 2, 3, 4, 5], new(9, 0), new(17, 0), "Asia/Tokyo"),
    }, "initial", ct);
}

string Id(int number) => $"CA{number:x32}";
Transfer TransferTo(string name, string code, string result, DateTimeOffset at, string purpose) =>
    new(Guid.NewGuid().ToString("N"), "fixture-delegation", "fixture-tool", code, name, "+815000000202", purpose, at, result);

var liveStart = now.AddSeconds(-78);
await records.Update<CallRecord>("call", Id(1), _ => new(Id(1), "+815000000101", liveStart, publication.Id, publication.KnowledgeVersion)
{
    Status = "answering",
    Transcripts = [
        new("fixture-live", "assistant", liveStart, liveStart.AddSeconds(2), "お電話ありがとうございます。ご用件をお聞かせください。"),
        new("fixture-live", "caller", liveStart.AddSeconds(4), liveStart.AddSeconds(6), "先月の請求書を再発行していただけますか？"),
        new("fixture-live", "assistant", liveStart.AddSeconds(8), liveStart.AddSeconds(11), "請求書の再発行ですね。経理担当へおつなぎしてもよろしいでしょうか。"),
    ],
}, ct);
await records.Update<CallRecord>("call", Id(2), _ => new(Id(2), "+815000000102", now.AddSeconds(-31), publication.Id, publication.KnowledgeVersion)
{
    Status = "transferring",
    Transfers = [TransferTo("営業", "sales", "dialing", now.AddSeconds(-4), "サービスの見積もり")],
}, ct);

for (var i = 3; i <= 7; i++)
{
    var start = now.AddMinutes(-17 * i);
    var end = start.AddMinutes(2);
    var item = i;
    await records.Update<CallRecord>("call", Id(i), _ => new(Id(item), $"+81500000010{item}", start, publication.Id, publication.KnowledgeVersion)
    {
        Ended = end,
        Status = item switch { 3 => "transferred", 4 => "interrupted", 7 => "after_hours", _ => "completed" },
        Partial = item == 4,
        RecordingReady = item != 4,
        Transfers = item == 3 ? [TransferTo("経理", "billing", "completed", start.AddMinutes(1), "請求書の再発行") with { Ended = end }] : [],
    }, ct);
}

var archivedAt = now.AddMinutes(-68);
var segment = new AudioSegment("11111111111141118111111111111111", archivedAt, archivedAt.AddSeconds(6));
var archived = await calls.Update(Id(4), old => old with
{
    Ended = segment.Ended,
    Segments = [segment],
    RecordingReady = false,
    KnowledgeIds = ["K-001"],
    Disconnects = [new(segment.Id, "twilio", segment.Ended!.Value, "接続が途中で終了しました。")],
}, ct);
var capture = recorder.Begin(archived, segment.Id, 1);
capture.Transcript(new(segment.Id, "assistant", archivedAt, archivedAt.AddSeconds(2), "お電話ありがとうございます。ご用件をお聞かせください。"));
capture.Transcript(new(segment.Id, "caller", archivedAt.AddSeconds(2), archivedAt.AddSeconds(3), "電話の受付時間を教えてください。"));
capture.Transcript(new(segment.Id, "assistant", archivedAt.AddSeconds(4), archivedAt.AddSeconds(5), "平日の午前9時から午後5時までです。"));
var frame = Enumerable.Range(0, 160).Select(i =>
{
    var sample = new byte[1];
    AudioCodec.Encode(sample, Codec.Pcmu, (short)(2000 * Math.Sin(i * Math.PI / 10)));
    return sample[0];
}).ToArray();
for (var i = 0; i < 300; i++)
{
    var at = archivedAt.AddMilliseconds(i * 20);
    capture.Audio("caller", new(i, at, i is >= 175 and < 220 ? FrameBuffer.Silence : frame, i is >= 175 and < 220 ? "missing" : "received"));
    if (i < 150)
    {
        capture.Audio("assistant", new(i, at, frame, "sent"));
        capture.Audio("playback", new(i, at, [], "played"));
    }
}
capture.Complete();
await capture.Completion.WaitAsync(TimeSpan.FromSeconds(12));
await recovery.Recover(Id(4), ct);
var playable = (await calls.Get(Id(4), ct))!.Segments.Single();
if (await app.Services.GetRequiredService<IAudioStore>().Get(playable.PlaybackKey(Id(4)), ct) is not { Length: > 44 })
{
    throw new InvalidOperationException("Expected recovered WAV in Azurite.");
}
Console.WriteLine("Fixture ready: settings, live calls, history, and a recovered WAV in Azurite");
await app.RunAsync();

static string Required(string name) =>
    Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Missing fixture configuration: {name}");

sealed class DemoPublisher : IAgentPublisher
{
    public Task<string> Publish(Prompts prompts, CancellationToken ct) => Task.FromResult("demo");
}

sealed class DemoTwilio : ITwilioUpdates
{
    public Task Update(string call, Twilio.TwiML.VoiceResponse response, CancellationToken ct) => Task.CompletedTask;
}

sealed class DemoAzureLive : ILiveConnection
{
    public Task<JsonSocket> Connect(string version, Prompts prompts, CancellationToken ct) =>
        Task.FromException<JsonSocket>(new InvalidOperationException("The screenshot fixture has no external voice session."));
}

sealed class DemoSpeechCredential : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The screenshot fixture uses simulated captions.");

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        ValueTask.FromException<AccessToken>(new InvalidOperationException("The screenshot fixture uses simulated captions."));
}
