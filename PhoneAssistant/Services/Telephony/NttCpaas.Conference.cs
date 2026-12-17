using System.Net.Http.Headers;
using System.Text.Json;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>会議参加者を個別に制御し、転送中も発信者の回線を維持します。</summary>
public sealed partial class NttCpaas
{
    private string From => options.NttCpaasNumber.TrimStart('+');

    /// <summary>拒否対象の自局番号、ブラウザー部署、未検証の回線を除きます。</summary>
    /// <param name="target">公開版の部署。</param>
    /// <returns>転送可能なら真。</returns>
    internal bool CanDial(Department target) => Enabled && options.NttCpaasTransferEnabled &&
        target.Enabled && !target.WebReception && SettingsService.NormalizeNumber("+" + From) != null &&
        SettingsService.NormalizeNumber(target.Number) is { } number && !Accepts(number);

    /// <summary>再接続を試行に結び付け、以前の接続の再利用を防ぎます。</summary>
    /// <param name="id">元の着信の履歴キー。</param>
    /// <param name="generation">再接続の試行 ID。初回は空。</param>
    /// <param name="token">接続時に返された署名。</param>
    /// <returns>署名が正しければ真。</returns>
    internal bool ValidGeneration(string id, string generation, string token) =>
        Enabled && IsHistoryId(id) && Equal(token, Token(generation.Length == 0 ? id : id + ":" + generation));

    /// <summary>着信に音声通話を追加し、制御に必要な識別子を読み取ります。</summary>
    /// <param name="id">元の着信の履歴キー。</param>
    /// <param name="ct">処理の中断通知。</param>
    /// <param name="generation">再接続の試行 ID。初回は空。</param>
    /// <returns>会議と通話の識別子。応答本文がなければ空。</returns>
    internal async Task<NttLink?> Connect(string id, CancellationToken ct, string generation = "")
    {
        var result = await Request(
            HttpMethod.Post,
            $"calls/{Raw(id[2..])}/connect",
            new
            {
                callRequest = new
                {
                    endpoint = new { type = "WEBSOCKET", websocketEndpointConfigId = options.NttCpaasWebsocketEndpointConfigId },
                    customData = new { historyId = id, generation, token = Token(generation.Length == 0 ? id : id + ":" + generation) },
                },
            },
            ct);
        if (result.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        return new(Raw(result.GetProperty("conference").Text("id")), Raw(result.GetProperty("call").Text("id")), generation);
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
        var number = SettingsService.NormalizeNumber(item.Number) ?? throw new InvalidDataException();
        if (Accepts(number))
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
                    endpoint = new { type = "PHONE", phoneNumber = number[1..] },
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

    private static string Raw(string value) => IsHistoryId("NT" + value) ? value : throw new InvalidDataException();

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
