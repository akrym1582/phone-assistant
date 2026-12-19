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

/// <summary>
/// 電話応対に使う設定の検証、公開、読み取りを担当します。公開に失敗した場合も、既存の着信と次の着信が参照する版を保ちます。
/// </summary>
/// <param name="records">公開版と現在版への参照を保持するストア。</param>
/// <param name="options">有効な場合だけ改善案の検索試験を再確認します。</param>
/// <param name="publisher">挨拶や応対方針に対応する 応対設定の版を作るサービス。</param>
public sealed class SettingsService(IRecords records, IAgentPublisher publisher, PhoneOptions? options = null)
{
    /// <summary>
    /// YAML に四つの応対方針が揃っていることを確認します。着信後に初めて文面の不足が分かる事態を防ぎます。
    /// </summary>
    /// <param name="yaml">管理画面で編集したプロンプトの YAML。</param>
    /// <returns>用途ごとに取り出したプロンプト。</returns>
    /// <exception cref="FormatException">必須項目が空、または入力サイズが許容範囲を超えた場合。</exception>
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

    /// <summary>
    /// CSV を検証してから検索資料にします。引用符や改行を含むセルを尊重し、同じ ID で違う回答が選ばれることを防ぎます。
    /// </summary>
    /// <param name="csv">UTF-8 から読み出した CSV テキスト。</param>
    /// <returns>公開版に保存できるナレッジの一覧。</returns>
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
            string Field(string name) => reader.GetField(name) ?? string.Empty;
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

    /// <summary>
    /// 受電時刻を設定のタイムゾーンに直し、その日の営業開始または前日から続く時間帯に含まれるか判定します。
    /// </summary>
    /// <param name="hours">曜日と時間帯を含む営業時間。</param>
    /// <param name="now">着信を受けた時刻。</param>
    /// <returns>この時刻に AI 応答を開始してよい場合は true。</returns>
    public static bool IsOpen(OfficeHours hours, DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(hours.TimeZone));
        var day = (int)local.DayOfWeek;
        var time = TimeOnly.FromDateTime(local.DateTime);
        return hours.Opens <= hours.Closes
            ? hours.Days.Contains(day) && (hours.Opens == hours.Closes || (time >= hours.Opens && time < hours.Closes))
            : (hours.Days.Contains(day) && time >= hours.Opens) || (hours.Days.Contains((day + 6) % 7) && time < hours.Closes);
    }

    /// <summary>
    /// 発音や表記が少し異なる問い合わせも検索し、AI が回答の根拠を判断できる候補を短い一覧に絞ります。
    /// </summary>
    /// <param name="knowledge">通話時に固定された公開ナレッジ。</param>
    /// <param name="query">発信者の用件から作った検索語。</param>
    /// <returns>関連度の高い順で最大 5 件の候補。該当がなければ空です。</returns>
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

    /// <summary>
    /// 新規着信と管理画面が参照する現在の公開版を読み取ります。初回公開前に限り、組み込みの初期設定を返します。
    /// </summary>
    /// <param name="ct">ストアの読み取りを中止するためのトークン。</param>
    /// <returns>現在の設定と検証済みナレッジ。</returns>
    public async Task<Publication> Current(CancellationToken ct)
    {
        var pointer = await records.Read<PublicationPointer>("settings", "current", ct);
        return pointer is null ? Publication.Initial : await Get(pointer.PublicationId, ct);
    }

    /// <summary>
    /// 着信時点で選んだ版を、新たな公開の影響を受けずに読み直します。転送で AI に戻る通話も同じ方針を引き継げます。
    /// </summary>
    /// <param name="id">通話履歴に記録されている公開版の識別子。</param>
    /// <param name="ct">ストアの読み取りを中止するためのトークン。</param>
    /// <returns>指定した版の設定。</returns>
    /// <exception cref="InvalidOperationException">通話が参照する公開版が見つからなかった場合。</exception>
    public async Task<Publication> Get(string id, CancellationToken ct)
    {
        if (id == "initial")
        {
            return Publication.Initial;
        }

        var publication = await records.Read<Publication>("publication", id, ct)
            ?? throw new InvalidOperationException("The call's published settings could not be loaded.");
        var csv = await records.Read<string>("knowledge", publication.KnowledgeVersion, ct)
            ?? throw new InvalidOperationException("公開版のナレッジを取得できません。");
        return publication with { Settings = publication.Settings with { KnowledgeCsv = csv }, Knowledge = ParseKnowledge(csv) };
    }

    /// <summary>
    /// 設定を検証し、必要な 応対設定の版を作成してから管理画面の公開版を更新します。編集中に別の公開が完了した場合は編集をやり直せます。
    /// </summary>
    /// <param name="settings">今回公開する設定一式。</param>
    /// <param name="expected">編集を始めた時点の公開版の識別子。</param>
    /// <param name="ct">保存と外部サービスへの発行を中止するためのトークン。</param>
    /// <returns>公開された設定、ナレッジ、音声エージェントの版。</returns>
    /// <exception cref="PublicationConflict">ほかの編集者が先に公開した場合。</exception>
    public async Task<Publication> Publish(SettingsInput settings, string expected, CancellationToken ct) =>
        (await PublishWithPrior(settings, expected, ct)).Next;

    /// <summary>国内番号を国際形式に揃え、不明な番号は照合対象から外します。</summary>
    /// <param name="input">着信情報または設定画面の番号。</param>
    /// <returns>国際形式に変換できない場合は null。</returns>
    internal static string? NormalizeNumber(string? input)
    {
        var value = Regex.Replace(input ?? string.Empty, @"[ ()-]", string.Empty);
        if (Regex.IsMatch(value, @"^0[1-9][0-9]{8,9}\z"))
        {
            value = "+81" + value[1..];
        }
        else if (Regex.IsMatch(value, @"^81[1-9][0-9]{8,9}\z"))
        {
            value = "+" + value;
        }

        return Regex.IsMatch(value, @"^\+[1-9][0-9]{7,14}\z") ? value : null;
    }

    /// <summary>公開時と接続時に同じ挨拶と権限を使えるよう、転送元に合わせて指示を組み立てます。</summary>
    /// <param name="common">氏名を展開する前の共通指示。</param>
    /// <param name="person">有効な転送元。未通知や未登録なら空。</param>
    /// <param name="rules">着信に適用する応対条件。</param>
    /// <returns>本人の氏名と許可範囲を反映した指示。</returns>
    internal static Prompts Customize(Prompts common, Person? person, ForwardingRules rules)
    {
        var name = person?.Name.Trim() ?? "担当者";
        string Expand(string template) => template.Replace("{name}", name, StringComparison.Ordinal);

        var greeting = common.Greeting;
        var system = common.System;
        if (person is not null)
        {
            system += "\n転送元の担当者は{name}です。最初に不在を案内してください。\n" + person.Prompt;
            if (!string.IsNullOrWhiteSpace(person.Greeting))
            {
                greeting = person.Greeting;
            }
            else if (!common.Greeting.Contains("{name}", StringComparison.Ordinal))
            {
                greeting = "{name}はただいま電話に出られません。ご用件をお聞かせください。";
            }

            if (!greeting.Contains("{name}", StringComparison.Ordinal) && !greeting.Contains(name, StringComparison.Ordinal))
            {
                greeting = "{name}はただいま電話に出られません。" + greeting;
            }
        }
        else
        {
            system += "\n転送元の氏名は推測しないでください。" + (rules.AllowQa
                ? "質問を受け付け、公開ナレッジに基づいて回答してください。"
                : "質問に回答せず、ご用件を伺ってください。");
        }

        var transfer = rules.AllowTransfer;
        return new(
            Expand(system),
            Expand(greeting),
            transfer ? Expand(common.Routing) : string.Empty,
            transfer ? Expand(common.Fallback) : "回答できない場合は伝言を受け付けてください。")
        {
            AllowQa = rules.AllowQa,
            AllowTransfer = transfer,
        };
    }

    /// <summary>監査で版の取り違えが起きないよう、競合確認に使った設定も返します。</summary>
    /// <param name="settings">公開する設定。</param>
    /// <param name="expected">編集開始時の公開版。</param>
    /// <param name="ct">公開の中止要求。</param>
    /// <returns>更新前の設定と新しい公開版。</returns>
    internal async Task<(SettingsInput Prior, Publication Next)> PublishWithPrior(SettingsInput settings, string expected, CancellationToken ct)
    {
        var prior = await Current(ct);
        if (prior.Id != expected)
        {
            throw new PublicationConflict();
        }

        settings = Reception.Validate(settings);
        var prompts = ParsePrompts(settings.PromptsYaml);
        var knowledge = ParseKnowledge(settings.KnowledgeCsv);
        settings = Validate(settings);
        var proposals = options?.KnowledgeProposalsEnabled == true && prior.Settings.KnowledgeCsv != settings.KnowledgeCsv
            ? await KnowledgeProposals.ValidatePublication(records, prior, knowledge, ct) : prior.ProposalVersions;
        if (settings.UnknownForwarder is { } fallback)
        {
            var email = fallback.Email?.Trim() ?? string.Empty;
            if ((fallback.Notify || email.Length > 0) &&
                (!System.Net.Mail.MailAddress.TryCreate(email, out var mailbox) || mailbox.Address != email || email.Any(char.IsControl)))
            {
                throw new FormatException("転送元が不明な場合の報告先メールアドレスを確認してください。");
            }

            settings = settings with { UnknownForwarder = fallback with { Email = email } };
        }

        var numbers = new HashSet<string>();
        var people = new List<Person>();
        foreach (var person in settings.People ?? throw new FormatException("個人設定を確認してください。"))
        {
            if (person is null || string.IsNullOrWhiteSpace(person.Name) || NormalizeNumber(person.Number) is not { } number ||
                !numbers.Add(number) || person.Greeting is null || person.Prompt is null ||
                !System.Net.Mail.MailAddress.TryCreate(person.Email, out var address) || address.Address != person.Email)
            {
                throw new FormatException("個人設定の氏名・番号（重複不可）・メールアドレスを確認してください。");
            }

            people.Add(person with { Number = number });
        }

        settings = settings with { People = [.. people] };
        var id = Guid.NewGuid().ToString("N");
        const int revision = 2;
        var reusable = prior.PromptRevision == revision && prior.Settings.PromptsYaml == settings.PromptsYaml;
        var common = Customize(prompts, null, settings.Resolve(null).Rules);
        var agent = reusable && common == Customize(prompts, null, prior.Settings.Resolve(null).Rules) && publisher.CanReuse(prior.AgentVersion)
            ? prior.AgentVersion : await publisher.Publish(common, ct);
        var next = new Publication(id, prior.Id != "initial" && prior.Settings.KnowledgeCsv == settings.KnowledgeCsv ? prior.KnowledgeVersion : id, agent, settings, knowledge) { PromptRevision = revision, ProposalVersions = proposals };
        foreach (var person in people.Where(p => p.Enabled))
        {
            var custom = Customize(prompts, person, settings.Resolve(person.Number).Rules);
            var (previous, priorRules) = prior.Settings.Resolve(person.Number);
            next.Versions[person.Number] = previous != null && prior.Versions.TryGetValue(person.Number, out var version) && publisher.CanReuse(version) &&
                reusable && Customize(prompts, previous, priorRules) == custom
                ? version : await publisher.Publish(custom, ct);
        }

        if (next.KnowledgeVersion == id)
        {
            await records.Update<string>("knowledge", id, old => old ?? settings.KnowledgeCsv, ct);
        }

        var stored = next with { Settings = settings with { KnowledgeCsv = string.Empty }, Knowledge = [] };
        await records.Update<Publication>("publication", id, old => old ?? stored, ct);
        await records.Update<PublicationPointer>(
            "settings",
            "current",
            old => (old?.PublicationId ?? "initial") == expected
            ? new(id) : throw new PublicationConflict(),
            ct);
        return (prior.Settings, next);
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

    private static SettingsInput Validate(SettingsInput settings)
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
            (d.Operators?.Any(id => id is null || !Regex.IsMatch(id, @"^[0-9a-fA-F-]{36}/[0-9a-fA-F-]{36}$") ||
                !Guid.TryParse(id[..36], out _) || !Guid.TryParse(id[37..], out _)) ?? false)) ||
            settings.Departments.Select(d => d.Id).Distinct().Count() != settings.Departments.Length)
        {
            throw new FormatException("部署 ID、名称、業務説明、受電担当者の登録用 ID を確認してください。");
        }

        return settings with { Departments = [.. settings.Departments.Select(NormalizeDepartment)] };

        static Department NormalizeDepartment(Department department)
        {
            if (NormalizeNumber(department.Number) is { } number)
            {
                return department with { Number = number };
            }

            if (department.Enabled && !department.WebReception)
            {
                throw new FormatException("転送先番号は国内形式（03-1234-5678 など）または + で始まる国際形式で入力してください。");
            }

            return department;
        }
    }
}
