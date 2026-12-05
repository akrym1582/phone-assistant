using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CsvHelper;
using CsvHelper.Configuration;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace PhoneAssistant.Services;

public interface IAgentPublisher
{
    Task<string> Publish(Prompts prompts, CancellationToken ct);
}

public sealed class SettingsService(IRecords records, IAgentPublisher publisher)
{
    public async Task<Publication> Current(CancellationToken ct)
    {
        var pointer = await records.Read<Pointer>("settings", "current", ct);
        return pointer is null ? Publication.Initial : await Get(pointer.PublicationId, ct);
    }

    public async Task<Publication> Get(string id, CancellationToken ct) =>
        id == "initial" ? Publication.Initial : await records.Read<Publication>("publication", id, ct)
            ?? throw new InvalidOperationException("The call's published settings could not be loaded.");

    public async Task<Publication> Publish(SettingsInput settings, string expected, CancellationToken ct)
    {
        var prior = await Current(ct);
        if (prior.Id != expected)
        {
            throw new PublicationConflict();
        }

        var prompts = ParsePrompts(settings.PromptsYaml);
        var knowledge = ParseKnowledge(settings.KnowledgeCsv);
        Validate(settings);
        var id = Guid.NewGuid().ToString("N");
        var agent = prior.Settings.PromptsYaml == settings.PromptsYaml && prior.AgentVersion.Length > 0
            ? prior.AgentVersion : await publisher.Publish(prompts, ct);
        var next = new Publication(id, prior.Settings.KnowledgeCsv == settings.KnowledgeCsv ? prior.KnowledgeVersion : id, agent, settings, knowledge);
        await records.Update<Publication>("publication", id, old => old ?? next, ct);
        await records.Update<Pointer>("settings", "current", old => (old?.PublicationId ?? "initial") == expected
            ? new(id) : throw new PublicationConflict(), ct);
        return next;
    }

    public static Prompts ParsePrompts(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml) || yaml.Length > 32_000)
        {
            throw new FormatException("YAML のサイズまたは内容を確認してください。");
        }

        var fields = new DeserializerBuilder().WithDuplicateKeyChecking().WithNamingConvention(CamelCaseNamingConvention.Instance)
            .Build().Deserialize<Dictionary<string, string>>(yaml);
        string Required(string key) => fields is not null && fields.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new FormatException($"YAML に {key} を指定してください。");
        return new(Required("system"), Required("greeting"), Required("routing"), Required("fallback"));
    }

    public static Knowledge[] ParseKnowledge(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv) || csv.Length > 250_000)
        {
            throw new FormatException("CSV のサイズまたは内容を確認してください。");
        }

        using var reader = new CsvReader(new StringReader(csv.TrimStart('\uFEFF')), new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            DetectColumnCountChanges = true,
            ExceptionMessagesContainRawData = false,
            TrimOptions = TrimOptions.Trim,
        });
        string[] headers = ["id", "category", "question", "answer", "keywords"];
        if (!reader.Read() || !reader.ReadHeader() || reader.HeaderRecord is not { } names
            || headers.Any(name => names.Count(n => n == name) != 1))
        {
            throw new FormatException("CSV の必須列は id,category,question,answer,keywords です。");
        }

        List<Knowledge> entries = [];
        HashSet<string> ids = new(StringComparer.Ordinal);
        while (reader.Read())
        {
            string Field(string name) => reader.GetField(name) ?? "";
            var item = new Knowledge(Field("id"), Field("category"), Field("question"), Field("answer"), Field("keywords"));
            if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Question) ||
                string.IsNullOrWhiteSpace(item.Answer) || !ids.Add(item.Id))
            {
                throw new FormatException("CSV の ID、質問、回答は必須です。ID は一意にしてください。");
            }

            entries.Add(item);
        }

        return [.. entries];
    }

    public static bool IsOpen(OfficeHours hours, DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(hours.TimeZone));
        var day = (int)local.DayOfWeek;
        var time = TimeOnly.FromDateTime(local.DateTime);
        return hours.Opens <= hours.Closes
            ? hours.Days.Contains(day) && (hours.Opens == hours.Closes || (time >= hours.Opens && time < hours.Closes))
            : (hours.Days.Contains(day) && time >= hours.Opens) || (hours.Days.Contains((day + 6) % 7) && time < hours.Closes);
    }

    public static Knowledge[] Search(Knowledge[] knowledge, string query)
    {
        var needle = Normalize(query);
        return needle.Length == 0 ? [] : knowledge.Select(item =>
        {
            var score = (Score(needle, Normalize(item.Question)) * 2) + Score(needle, Normalize(item.Category));
            score += Regex.Split(item.Keywords, @"[\s,、;；]+").Select(keyword => Score(needle, Normalize(keyword))).DefaultIfEmpty().Max() * 3;
            return (item, score);
        }).Where(hit => hit.score > 0).OrderByDescending(hit => hit.score).ThenBy(hit => hit.item.Id).Take(5).Select(hit => hit.item).ToArray();
    }

    private static double Score(string query, string entry)
    {
        if (entry.Length == 0)
        {
            return 0;
        }

        if (entry == query || (entry.Length >= 2 && query.Contains(entry, StringComparison.Ordinal)) ||
            (query.Length >= 2 && entry.Contains(query, StringComparison.Ordinal)))
        {
            return 1;
        }

        var matches = Enumerable.Range(0, query.Length - 1).Select(i => query.Substring(i, 2)).Distinct()
            .Count(gram => entry.Contains(gram, StringComparison.Ordinal));
        return matches >= 2 ? 0.5 * matches / (query.Length - 1) : 0;
    }

    private static string Normalize(string text) => string.Concat(text.Normalize(NormalizationForm.FormKC).ToLowerInvariant()
        .Where(char.IsLetterOrDigit).Select(c => c is >= 'ァ' and <= 'ヶ' ? (char)(c - 0x60) : c));

    private static void Validate(SettingsInput settings)
    {
        if (settings.Hours is null || settings.Hours.Days is null || settings.Hours.Days.Any(d => d is < 0 or > 6) ||
            settings.SegmentSeconds is < 1 or > 5 || settings.RetentionDays is < 1 or > 30 ||
            string.IsNullOrWhiteSpace(settings.Notice) || string.IsNullOrWhiteSpace(settings.ClosedMessage))
        {
            throw new FormatException("応答文、営業時間、録音設定を確認してください。");
        }

        _ = TimeZoneInfo.FindSystemTimeZoneById(settings.Hours.TimeZone);
        if (settings.Departments is null || settings.Departments.Any(d => d is null || string.IsNullOrWhiteSpace(d.Id) ||
            d.Id.Length > 80 || string.IsNullOrWhiteSpace(d.Name) || string.IsNullOrWhiteSpace(d.Description) || d.Examples is null ||
            (d.Enabled && (d.Number is null || !Regex.IsMatch(d.Number, @"^\+[1-9][0-9]{7,14}$")))) ||
            settings.Departments.Select(d => d.Id).Distinct().Count() != settings.Departments.Length)
        {
            throw new FormatException("部署ID、名称、業務説明、有効な部署の E.164 転送先を確認してください。");
        }
    }

    private sealed record Pointer(string PublicationId);
}

public sealed class PublicationConflict : Exception;
