using System.Net.Http.Headers;
using System.Text.Json;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>会議参加者を個別に制御し、転送中も発信者の回線を維持します。</summary>
public sealed partial class NttCpaas
{
    private string From => (SettingsService.NormalizeNumber(options.NttCpaasNumber)
        ?? SettingsService.NormalizeNumber("+" + options.NttCpaasNumber))?[1..] ?? string.Empty;

    /// <summary>転送と復旧で共通の終話状態を判定します。</summary>
    /// <param name="state">回線の状態。</param>
    /// <returns>終話が確定した場合だけ真。</returns>
    internal static bool Terminal(string state) => state is "FINISHED" or "FAILED" or "CANCELLED" or "NO_ANSWER" or "BUSY";

    /// <summary>拒否対象の自局番号、ブラウザー部署、未検証の回線を除きます。</summary>
    /// <param name="target">公開版の部署。</param>
    /// <returns>転送可能なら真。</returns>
    internal bool CanDial(Department target) => Enabled && options.NttCpaasTransferEnabled &&
        target.Enabled && !target.WebReception &&
        SettingsService.NormalizeNumber(target.Number) is { } number && !Accepts(number);

    /// <summary>初回と復旧の両方で保存した試行に署名を結び付けます。</summary>
    /// <param name="lease">有効期限を持つ音声接続の予約。</param>
    /// <param name="hello">接続先が返したカスタムデータ。</param>
    /// <returns>署名と世代が一致すれば真。</returns>
    internal bool Authenticate(MediaLease lease, JsonElement hello) =>
        Enabled && hello.Text("historyId") == lease.Id && hello.Text("attemptId") == lease.Attempt &&
        hello.Text("generation") == Generation(lease) && Equal(hello.Text("token"), Signature(lease));

    /// <summary>初回だけ着信に接続し、復旧時は既存会議へ音声通話を追加します。</summary>
    /// <param name="lease">発信前に永続化した試行。</param>
    /// <param name="conference">初回のみ空。会議消失時に着信への再接続は行いません。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>応答した会議と音声通話の ID。</returns>
    internal async Task<NttLink> Connect(MediaLease lease, string? conference, CancellationToken ct)
    {
        var path = conference == null ? $"calls/{Raw(lease.Id[2..])}/connect" : $"conferences/{Raw(conference)}/call";
        var result = await Request(
            HttpMethod.Post,
            path,
            new
            {
                callRequest = new
                {
                    endpoint = new { type = "WEBSOCKET", websocketEndpointConfigId = options.NttCpaasWebsocketEndpointConfigId },
                    customData = new { historyId = lease.Id, generation = Generation(lease), attemptId = lease.Attempt, token = Signature(lease) },
                },
            },
            ct);
        var room = Raw(result.GetProperty("conference").Text("id"));
        var media = Raw(result.GetProperty("call").Text("id"));
        if ((conference != null && room != conference) || media == lease.Id[2..])
        {
            throw new InvalidDataException();
        }

        return new(room, media, Generation(lease));
    }

    /// <summary>AI の送話と受話を同時に切り替えます。</summary>
    /// <param name="link">着信に対応する会議と AI 通話。</param>
    /// <param name="muted">転送中は真、復帰時は偽。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    internal Task Silence(NttLink link, bool muted, CancellationToken ct) =>
        Request(HttpMethod.Patch, $"conferences/{Raw(link.Conference)}/call/{Raw(link.Media)}", new { muted, deaf = muted }, ct, false);

    /// <summary>予約済みの部署を一回だけ呼び出します。</summary>
    /// <param name="link">着信に対応する会議と AI 通話。</param>
    /// <param name="item">部署を確定した試行。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>部署側の通話 ID。</returns>
    internal async Task<string> Dial(NttLink link, Transfer item, CancellationToken ct)
    {
        var number = SettingsService.NormalizeNumber(item.Number);
        if (item.WebIdentity == null ? number == null || Accepts(number) : !Browser)
        {
            throw new InvalidDataException();
        }

        var result = await Request(
            HttpMethod.Post,
            $"conferences/{Raw(link.Conference)}/call",
            new
            {
                callRequest = new
                {
                    endpoint = item.WebIdentity is { } identity ? (object)new { type = "WEBRTC", identity } : new { type = "PHONE", phoneNumber = number![1..] },
                    from = From,
                    connectTimeout = 20,
                    customData = new { transferId = item.Id },
                },
                connectOnEarlyMedia = false,
            },
            ct);
        return Raw(result.GetProperty("call").Text("id"));
    }

    /// <summary>応答消失時に会議の参加者を確認します。</summary>
    /// <param name="link">着信に対応する会議と AI 通話。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>会議の状態。</returns>
    internal Task<JsonElement> Conference(NttLink link, CancellationToken ct) =>
        Request(HttpMethod.Get, $"conferences/{Raw(link.Conference)}", null, ct);

    /// <summary>通知欠落時に回線の状態を確認します。</summary>
    /// <param name="raw">接頭辞を含まない通話 ID。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>指定された通話の状態。</returns>
    internal Task<JsonElement> Inspect(string raw, CancellationToken ct) =>
        Request(HttpMethod.Get, $"calls/{Raw(raw)}", null, ct);

    /// <summary>回線の接続を確認します。照会不能や遷移中は操作を保留させます。</summary>
    /// <param name="raw">接頭辞を含まない通話 ID。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>接続中は真、終話済みまたは存在しない場合は偽。</returns>
    internal async Task<bool> Active(string raw, CancellationToken ct)
    {
        string status;
        try
        {
            status = (await Inspect(raw, ct)).Text("state");
        }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }

        return status == "ESTABLISHED" ? true : Terminal(status) ? false : throw new InvalidDataException();
    }

    /// <summary>会議全体を切らず、指定した通話だけを終了します。</summary>
    /// <param name="raw">接頭辞を含まない通話 ID。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <returns>処理の完了を表すタスク。</returns>
    internal async Task End(string raw, CancellationToken ct)
    {
        try
        {
            await Request(HttpMethod.Post, $"calls/{Raw(raw)}/hangup", new { }, ct, false);
        }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // 既に終了し、個別操作の対象がない場合です。
        }
    }

    private static string Generation(MediaLease lease) => lease.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Raw(string value) => IsHistoryId("NT" + value) ? value : throw new InvalidDataException();

    private string Signature(MediaLease lease) => Token(FormattableString.Invariant($"{lease.Id}:{lease.Generation}:{lease.Attempt}:{lease.TicketUntil}"));

    private async Task<JsonElement> Request(HttpMethod method, string path, object? body, CancellationToken ct, bool read = true)
    {
        using var client = clients.CreateClient("NttCpaas");
        client.Timeout = TimeSpan.FromSeconds(5);
        using var request = new HttpRequestMessage(method, new Uri(new Uri(options.NttCpaasBaseUrl), "/calls/1/" + path));
        request.Headers.Authorization = new AuthenticationHeaderValue("App", options.NttCpaasApiKey);
        if (body != null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return read && response.Content.Headers.ContentLength != 0 ? await response.Content.ReadFromJsonAsync<JsonElement>(ct) : default;
    }
}
