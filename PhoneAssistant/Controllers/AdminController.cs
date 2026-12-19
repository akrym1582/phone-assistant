using System.ComponentModel.DataAnnotations;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;
using PhoneAssistant.Services;

namespace PhoneAssistant.Controllers;

/// <summary>
/// 認可された社内利用者に設定、通話履歴、ライブ通知を提供します。設定の変更には閲覧とは別のロールが必要です。
/// </summary>
/// <param name="settings">公開設定を読み取り、管理者の編集を公開するサービス。</param>
/// <param name="calls">通話一覧や着信の詳細を取得する履歴サービス。</param>
/// <param name="audio">認可を通った利用者へ録音を配信する保存先。</param>
[ApiController]
[Authorize(Policy = "View")]
[Route("api")]
public sealed class AdminController(SettingsService settings, Calls calls, IAudioStore audio) : ControllerBase
{
    /// <summary>
    /// 認可を通過した利用者の名前と、管理画面で公開操作を表示してよいかを返します。
    /// </summary>
    /// <returns>画面上のアカウント表示と編集可否。</returns>
    [HttpGet("identity")]
    public ActionResult<Identity> GetIdentity() => new Identity(User.Identity?.Name ?? string.Empty, User.IsInRole("Phone.Editor"), OperatorDesk.Identity(User));

    /// <summary>
    /// 現在利用されている設定を管理画面の編集開始点として取得します。
    /// </summary>
    /// <param name="ct">HTTP 要求のキャンセルをストアへ伝えるトークン。</param>
    /// <returns>設定の内容と同時更新を検出するための公開識別子。</returns>
    [HttpGet("settings")]
    public async Task<ActionResult<PublishedSettings>> GetSettings(CancellationToken ct)
    {
        var current = await settings.Current(ct);
        return new PublishedSettings(current.Id, current.KnowledgeVersion, current.AgentVersion, current.Settings);
    }

    /// <summary>
    /// 編集権限のある利用者による設定の公開を受け付けます。入力の問題、他の利用者の先行公開、外部サービスの失敗を区別して返します。
    /// </summary>
    /// <param name="request">編集を始めた版と公開したい変更内容。</param>
    /// <param name="ct">公開処理を中止するためのトークン。</param>
    /// <returns>成功時は新しい公開設定。失敗時は管理画面に表示する HTTP 応答。</returns>
    [HttpPut("settings")]
    [Authorize(Policy = "Edit")]
    public async Task<ActionResult<PublishedSettings>> Publish(PublishSettings request, CancellationToken ct)
    {
        if (Request.Headers["X-Phone-Admin"] != "1")
        {
            return BadRequest();
        }

        try
        {
            var change = await settings.PublishWithPrior(request.Settings, request.Expected, ct);
            HttpContext.Items[AdminAudit.PublicationKey] = change;
            var next = change.Next;
            return new PublishedSettings(next.Id, next.KnowledgeVersion, next.AgentVersion, next.Settings);
        }
        catch (PublicationConflict)
        {
            return Conflict(new ProblemDetails { Detail = "公開版が更新されました。最新の設定を読み込み直してください。" });
        }
        catch (Exception e) when (e is FormatException or YamlDotNet.Core.YamlException or CsvHelper.CsvHelperException or TimeZoneNotFoundException or ArgumentException)
        {
            return BadRequest(new ProblemDetails { Detail = "入力内容を確認してください。 " + e.Message });
        }
        catch (Exception e) when (e is HttpRequestException or Azure.Identity.AuthenticationFailedException or InvalidOperationException)
        {
            return Problem("応対設定を保存できません。Azure OpenAI の接続先とモデル設定も確認してください。現在の公開版を継続します。", statusCode: 502);
        }
    }

    /// <summary>
    /// ライブ画面を開いた直後や SSE が再接続した時点の、まだ終了していない通話を取得します。
    /// </summary>
    /// <param name="ct">取得を中止するためのトークン。</param>
    /// <returns>開始時刻の新しい順に並ぶ進行中の通話。</returns>
    [HttpGet("live")]
    public async Task<ActionResult<CallRecord[]>> Live(CancellationToken ct)
    {
        List<CallRecord> result = [];
        await foreach (var call in calls.Live(ct))
        {
            result.Add(call);
        }

        return result.OrderByDescending(c => c.Started).ToArray();
    }

    /// <summary>本日を含む過去30日分の着信を、保存中の全履歴から集計します。</summary>
    /// <param name="ct">集計の中止通知。</param>
    /// <returns>着信のない日を含む日付順の集計。</returns>
    [HttpGet("dashboard")]
    public async Task<DailyCalls[]> Dashboard(CancellationToken ct)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById((await settings.Current(ct)).Settings.Hours.TimeZone);
        DateOnly LocalDay(DateTimeOffset time) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, zone).DateTime);
        var today = LocalDay(DateTimeOffset.UtcNow);
        var days = Enumerable.Range(-29, 30).Select(offset => new DailyCalls(today.AddDays(offset))).ToArray();
        var recent = calls.HistoryStore() is { } db
            ? db.QueryStored<CallRecord>("call", new Microsoft.Azure.Cosmos.QueryDefinition("SELECT c.data FROM c WHERE c.data.started >= DateTimeAdd('day', -32, GetCurrentDateTime())"), ct)
            : calls.List(ct);
        await foreach (var call in recent)
        {
            var index = LocalDay(call.Started).DayNumber - days[0].Date.DayNumber;
            if (index >= 0 && index < days.Length)
            {
                days[index] = days[index].Add(call);
            }
        }

        return days;
    }

    /// <summary>
    /// 進行中の通話の変更を SSE として送ります。再接続時は最初にリセットを通知して、クライアントが古い一覧を使い続けないようにします。
    /// </summary>
    /// <param name="ct">ブラウザーが接続を閉じたときに通知を止めるトークン。</param>
    /// <returns>ブラウザーが継続して読み取る SSE 応答。</returns>
    [HttpGet("live/events")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IResult Events(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        Response.Headers["X-Accel-Buffering"] = "no";
        return TypedResults.ServerSentEvents(Changes(ct));
    }

    /// <summary>編集者に直近の操作と結果を新しい順に返します。</summary>
    /// <param name="records">監査を保存するリポジトリ。</param>
    /// <param name="before">前ページの末尾の操作 ID。省略時は最新から取得します。</param>
    /// <param name="ct">一覧取得の中止要求。</param>
    /// <returns>最大50件の操作記録。</returns>
    [Authorize(Policy = "Edit")]
    [HttpGet("audit")]
    public Task<AuditEntry[]> Audit([FromServices] IRecords records, [RegularExpression("^[0-9]{19}-[a-f0-9]{32}$")] string? before, CancellationToken ct) =>
        records.AuditPage(before ?? HttpContext.Items[AdminAudit.CursorKey] as string ?? "z", ct);

    /// <summary>
    /// 通話履歴の条件検索を受け付けます。詳細を確認する番号を見つけやすいよう、検索結果は新しい着信からページ単位で返します。
    /// </summary>
    /// <param name="q">会話と分析結果を横断する空白区切りの検索語。</param>
    /// <param name="number">国内番号全体は国際形式に統一して照合し、番号の一部は部分一致で検索します。</param>
    /// <param name="customerNumber">顧客履歴用。発信元を国際形式に統一して完全一致で照合します。</param>
    /// <param name="status">通話や転送の状態を示す値。</param>
    /// <param name="department">転送先の部署名に含まれる文字列。</param>
    /// <param name="person">担当者名の一部。</param>
    /// <param name="risk">リスク評価の一致条件。</param>
    /// <param name="from">含める着信の下限日時。省略すると下限なし。</param>
    /// <param name="to">含める着信の上限日時。この日時以降は結果に含めません。</param>
    /// <param name="offset">先頭から読み飛ばす件数。</param>
    /// <param name="ct">検索を中止するためのトークン。</param>
    /// <returns>条件に一致した合計件数と最大 50 件の要約。</returns>
    [HttpGet("calls")]
    public async Task<ActionResult<CallPage>> History(
        [StringLength(200)] string? q,
        string? number,
        string? customerNumber,
        string? status,
        string? department,
        string? person,
        string? risk,
        DateTimeOffset? from,
        DateTimeOffset? to,
        [Range(0, 10000)] int offset = 0,
        CancellationToken ct = default)
    {
        if (customerNumber == null && number?.TrimStart(' ', '(').StartsWith('0') == true && SettingsService.NormalizeNumber(number) is { } domestic)
        {
            customerNumber = domestic;
            number = null;
        }

        var phone = customerNumber == null ? null : CaseService.Phone(customerNumber);
        if (customerNumber != null && phone == null)
        {
            return BadRequest();
        }

        var terms = q?.Normalize(System.Text.NormalizationForm.FormKC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (calls.HistoryStore() is { } db && terms.Length == 0 && from == null && to == null)
        {
            var conditions = new Dictionary<string, (string Parameter, string? Value)>
            {
                ["""CONTAINS(c.data["from"], @number)"""] = ("@number", number),
                ["(c.data.status = @status OR EXISTS(SELECT VALUE t FROM t IN c.data.transfers WHERE t.result = @status))"] = ("@status", status),
                ["CONTAINS(c.data.personName, @person, true)"] = ("@person", person),
                ["c.data.assessment.risk = @risk"] = ("@risk", risk),
                ["EXISTS(SELECT VALUE t FROM t IN c.data.transfers WHERE CONTAINS(t.name, @department, true))"] = ("@department", department),
            };
            var filters = conditions.Where(x => x.Value.Value != null).ToArray();
            var where = filters.Length == 0 ? string.Empty : " WHERE " + string.Join(" AND ", filters.Select(x => x.Key));
            if (phone != null)
            {
                where += filters.Length == 0 ? " WHERE " : " AND ";
                where += """ARRAY_CONTAINS(@phones, REPLACE(REPLACE(REPLACE(REPLACE(c.data["from"], " ", ""), "-", ""), "(", ""), ")", ""))""";
            }

            var count = new Microsoft.Azure.Cosmos.QueryDefinition("SELECT COUNT(1) AS data FROM c" + where);
            var page = new Microsoft.Azure.Cosmos.QueryDefinition("SELECT c.data FROM c" + where + " ORDER BY c.data.started DESC, c.id DESC OFFSET @offset LIMIT 50")
                .WithParameter("@offset", offset);
            if (phone != null)
            {
                var numbers = new List<string> { phone, phone[1..] };
                if (phone.StartsWith("+81", StringComparison.Ordinal) && CaseService.Phone("0" + phone[3..]) == phone)
                {
                    numbers.Add("0" + phone[3..]);
                }

                count.WithParameter("@phones", numbers);
                page.WithParameter("@phones", numbers);
            }

            foreach (var (_, filter) in filters)
            {
                count.WithParameter(filter.Parameter, filter.Value);
                page.WithParameter(filter.Parameter, filter.Value);
            }

            var total = await db.Query<int>("call", count, ct).SingleOrDefaultAsync(ct);
            var rows = await db.QueryStored<CallRecord>("call", page, ct).Select(Summarize).ToArrayAsync(ct);
            return new CallPage(total, rows);
        }

        List<CallSummary> result = [];
        await foreach (var call in calls.List(ct))
        {
            if ((number is null || call.From.Contains(number, StringComparison.Ordinal)) &&
                (phone is null || CaseService.Phone(call.From) == phone) &&
                (status is null || call.Status == status || call.Transfers.Any(t => t.Result == status)) &&
                (person is null || call.PersonName?.Contains(person, StringComparison.OrdinalIgnoreCase) == true) &&
                (risk is null || call.Assessment?.Risk == risk) &&
                (department is null || call.Transfers.Any(t => t.Name.Contains(department, StringComparison.OrdinalIgnoreCase))) &&
                (from is null || call.Started >= from) && (to is null || call.Started < to) &&
                (terms.Length == 0 || Matches(call, terms)))
            {
                result.Add(Summarize(call));
            }
        }

        return new CallPage(result.Count, [.. result.OrderByDescending(c => c.Started).ThenByDescending(c => c.Id, StringComparer.Ordinal).Skip(offset).Take(50)]);

        static CallSummary Summarize(CallRecord call) => new(call.Id, call.From, call.Started, call.Ended, call.Status, call.Transfers.LastOrDefault()?.Name, call.Partial, call.PersonName, call.Assessment?.Summary, call.Assessment?.Risk, call.AnalysisState, call.MailState);
    }

    /// <summary>
    /// 一件の着信について、転送、文字起こし、録音区間をまとめて取得します。
    /// </summary>
    /// <param name="id">元の着信の CallSid。</param>
    /// <param name="ct">取得を中止するためのトークン。</param>
    /// <returns>対象の詳しい履歴。存在しない場合は 404 応答。</returns>
    [HttpGet("calls/{id}")]
    public async Task<ActionResult<CallRecord>> Detail(string id, CancellationToken ct) =>
        CallProviders.IsCallId(id) && await calls.Get(id, ct) is { } call ? call : NotFound();

    /// <summary>
    /// 指定された通話の録音区間をブラウザーで再生できる形で返します。録音が有効で、保存期間内に復元した区間だけを配信します。
    /// </summary>
    /// <param name="id">元の着信の CallSid。</param>
    /// <param name="segment">その着信の録音区間の識別子。</param>
    /// <param name="ct">保存先からの取得を中止するためのトークン。</param>
    /// <param name="download">保存用の Ogg Opus を要求する場合だけ有効にします。</param>
    /// <returns>ダウンロードまたは範囲指定を扱える WAV 応答。再生できる録音がない場合は 404 応答。</returns>
    [HttpGet("calls/{id}/recordings/{segment}")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> Recording(string id, string segment, CancellationToken ct, bool download = false)
    {
        Response.Headers.CacheControl = "no-store";
        if (!CallProviders.IsCallId(id) || !Guid.TryParseExact(segment, "N", out _) || await calls.Get(id, ct) is not { } call ||
            !call.Record || !call.RecordingReady || call.Started.AddDays(call.RetentionDays) <= DateTimeOffset.UtcNow ||
            call.Segments.SingleOrDefault(s => s.Id == segment && s.Available) is not { } recording)
        {
            return NotFound();
        }

        if (await RecordingWave.Open(audio, call, recording, ct) is not { } wav)
        {
            return NotFound();
        }

        if (!download)
        {
            return File(wav, "audio/wav", enableRangeProcessing: true);
        }

        await using (wav)
        {
            var kind = recording.OperatorAudio ? "operator" : "ai";
            Response.ContentType = "audio/ogg";
            Response.Headers.ContentDisposition = $"attachment; filename=\"{recording.Started.UtcDateTime:yyyyMMdd-HHmmss}Z-{kind}-{segment}.opus\"";
            await RecordingDownload.Write(wav, Response.Body, ct);
            return new EmptyResult();
        }
    }

    private static bool Matches(CallRecord call, string[] terms)
    {
        var review = call.Assessment;
        var text = string.Join("\n", call.Transcripts.Select(t => t.Text).Concat(
            [review?.Summary, review?.Caller, review?.Callback, review?.Reason, review?.Advice])).Normalize(System.Text.NormalizationForm.FormKC);
        return terms.All(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private async IAsyncEnumerable<SseItem<LiveChange>> Changes([EnumeratorCancellation] CancellationToken ct)
    {
        yield return new(new(string.Empty, null), "reset");
        Dictionary<string, DateTimeOffset> versions = [];
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var heartbeat = 0;
        do
        {
            HashSet<string> present = [];
            await foreach (var call in calls.Live(ct))
            {
                present.Add(call.Id);
                if (!versions.TryGetValue(call.Id, out var updated) || updated != call.Updated)
                {
                    versions[call.Id] = call.Updated;
                    yield return new(new(call.Id, call), "update");
                }
            }

            foreach (var id in versions.Keys.Where(id => !present.Contains(id)).ToArray())
            {
                versions.Remove(id);
                yield return new(new(id, null), "update");
            }

            if (++heartbeat % 10 == 0)
            {
                yield return new(new(string.Empty, null), "heartbeat");
            }
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    /// <summary>
    /// サインイン後に管理画面が使う利用者情報です。編集ボタンの表示に使い、API 自体の認可はサーバーで行います。
    /// </summary>
    /// <param name="Name">管理画面に表示する利用者名。</param>
    /// <param name="CanEdit">設定を公開できるロールを持つかどうか。</param>
    /// <param name="OperatorId">同じ担当者の端末内録音だけを再送するための識別子。取得できなければ再送しません。</param>
    public sealed record Identity(string Name, bool CanEdit, string? OperatorId);

    /// <summary>
    /// 編集の基準となる公開設定と関連する版を管理画面へ渡します。
    /// </summary>
    /// <param name="Id">編集開始時に保持し、次の公開要求で照合する設定版。</param>
    /// <param name="KnowledgeVersion">現在の検索資料の版。</param>
    /// <param name="AgentVersion">現在接続する アプリ内の応対設定の版。</param>
    /// <param name="Settings">管理画面に表示する設定の内容。</param>
    public sealed record PublishedSettings(string Id, string KnowledgeVersion, string AgentVersion, SettingsInput Settings);

    /// <summary>
    /// 管理者が確認した設定を一括で公開するための要求です。
    /// </summary>
    /// <param name="Expected">編集の元になった公開版。</param>
    /// <param name="Settings">検証して公開する設定一式。</param>
    public sealed record PublishSettings(string Expected, SettingsInput Settings);

    /// <summary>
    /// 履歴一覧で詳細を開く通話を選びやすくする要約です。
    /// </summary>
    /// <param name="Id">詳細画面を取得するときに使う元の着信の CallSid。</param>
    /// <param name="From">着信時の発信元。</param>
    /// <param name="Started">着信の開始時刻。</param>
    /// <param name="Ended">通話全体の終了時刻。進行中なら空です。</param>
    /// <param name="Status">通話の現在または最終状態。</param>
    /// <param name="Department">最後に転送を試みた部署。転送していなければ空です。</param>
    /// <param name="Partial">一部の録音が欠落したか、再生を確認できなかったかどうか。</param>
    /// <param name="PersonName">着信時の担当者。</param>
    /// <param name="Summary">用件の要約。</param>
    /// <param name="Risk">被害リスク。</param>
    /// <param name="AnalysisState">分析の状態。</param>
    /// <param name="MailState">メール処理の状態。</param>
    public sealed record CallSummary(string Id, string From, DateTimeOffset Started, DateTimeOffset? Ended, string Status, string? Department, bool Partial,
        string? PersonName, string? Summary, string? Risk, string? AnalysisState, string? MailState);

    /// <summary>
    /// 検索結果をページ表示するときに必要な一覧と総件数です。
    /// </summary>
    /// <param name="Total">ページに入りきらないものを含む一致件数。</param>
    /// <param name="Items">今回のページで表示する通話の要約。</param>
    public sealed record CallPage(int Total, CallSummary[] Items);
}
