using System.Text.Json.Serialization;

namespace PhoneAssistant.Models;

public sealed class PhoneOptions
{
    public string PublicOrigin { get; set; } = "";
    public string TwilioAccountSid { get; set; } = "";
    public string TwilioAuthToken { get; set; } = "";
    public string TwilioNumber { get; set; } = "";
    public string FoundryProject { get; set; } = "";
    public string Agent { get; set; } = "phone-assistant";
    public string LiveModel { get; set; } = "";
    public string ResponsesModel { get; set; } = "";
    public string Voice { get; set; } = "marin";
    public string CosmosEndpoint { get; set; } = "";
    public string CosmosDatabase { get; set; } = "phone";
    public string CosmosContainer { get; set; } = "records";
    public string BlobEndpoint { get; set; } = "";
    public string BlobContainer { get; set; } = "recordings";
    public string EntraTenantId { get; set; } = "";
    public string EntraClientId { get; set; } = "";
    public string EntraClientSecret { get; set; } = "";
    public bool LaunchVite { get; set; } = true;
}

public sealed record Prompts(string System, string Greeting, string Routing, string Fallback);
public sealed record Knowledge(string Id, string Category, string Question, string Answer, string Keywords);
public sealed record Department(string Id, string Name, string Description, string[] Examples, string Number, bool Enabled);
public sealed record OfficeHours(int[] Days, TimeOnly Opens, TimeOnly Closes, string TimeZone);
public sealed record SettingsInput(
    string PromptsYaml, string KnowledgeCsv, Department[] Departments, string Notice,
    OfficeHours Hours, string ClosedMessage, bool Record, int RetentionDays, int SegmentSeconds);

public sealed record Publication(string Id, string KnowledgeVersion, string AgentVersion, SettingsInput Settings, Knowledge[] Knowledge)
{
    public static Publication Initial { get; } = new("initial", "initial", "", new(
        Seed("prompts.yaml"), Seed("knowledge.csv"), [], "AIが応答します。応答区間を録音します。",
        new([0, 1, 2, 3, 4, 5, 6], new(0, 0), new(0, 0), "Asia/Tokyo"),
        "ただいま営業時間外です。", true, 30, 1), []);

    private static string Seed(string path)
    {
        using var reader = new StreamReader(typeof(Publication).Assembly.GetManifestResourceStream("PhoneAssistant." + path)!);
        return reader.ReadToEnd();
    }
}

public sealed record Transcript(string Segment, string Speaker, DateTimeOffset At, DateTimeOffset Until, string Text);
public sealed record Disconnect(string Segment, string Connection, DateTimeOffset At, string Reason);
public sealed record TimeRange(DateTimeOffset From, DateTimeOffset To, string Kind, string Track = "");
public sealed record AudioSegment(string Id, DateTimeOffset Started, DateTimeOffset? Ended = null, bool Available = false);
public sealed record Transfer(string Id, string Delegation, string ToolCall, string DepartmentId, string Name, string Number,
    string Purpose, DateTimeOffset Started, string Result, DateTimeOffset? Ended = null, DateTimeOffset? Answered = null);
public sealed record CallRecord(string Id, string From, DateTimeOffset Started, string PublicationId, string KnowledgeVersion)
{
    public string Status { get; init; } = "starting";
    public DateTimeOffset? Ended { get; init; }
    public DateTimeOffset Updated { get; init; } = Started;
    public int RetentionDays { get; init; } = 30;
    public bool Record { get; init; } = true;
    public Transcript[] Transcripts { get; init; } = [];
    public Disconnect[] Disconnects { get; init; } = [];
    public AudioSegment[] Segments { get; init; } = [];
    public AudioSegment[] AiSessions { get; init; } = [];
    public Transfer[] Transfers { get; init; } = [];
    public string[] KnowledgeIds { get; init; } = [];
    public TimeRange[] Ranges { get; init; } = [];
    public bool RecordingReady { get; init; }
    public bool Partial { get; init; }
    public Dictionary<string, int> DurableBatches { get; init; } = [];
    public string[] FinalUsage { get; init; } = [];
    [JsonPropertyName("ttl")]
    public int TimeToLive => Math.Max(1, (int)Math.Min(int.MaxValue, (Started.AddDays(RetentionDays) - DateTimeOffset.UtcNow).TotalSeconds));
}

public sealed record AudioFrame(long Index, DateTimeOffset At, byte[] Bytes, string State);
public sealed record AudioChunk(string Segment, string Track, int Sequence, AudioFrame[] Frames);
public sealed record LiveChange(string Id, CallRecord? Call);
