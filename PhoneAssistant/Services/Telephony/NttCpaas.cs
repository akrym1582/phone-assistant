using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>NTT CPaaS の接続先を固定し、通知の認証と通話ごとの音声接続を分離します。</summary>
/// <param name="options">契約先の URL、資格情報と受電番号。</param>
/// <param name="twilio">既存設定が有効な場合に優先する受電先。</param>
/// <param name="clients">別ホストへのリダイレクトを禁止したクライアントの供給元。</param>
public sealed class NttCpaas(PhoneOptions options, Telephony twilio, IHttpClientFactory clients)
{
    /// <summary>Gets a value indicating whether NTT CPaaS receives calls.</summary>
    /// <remarks>両方設定されたときは Twilio を優先します。</remarks>
    public bool Enabled => !twilio.Configured &&
        Uri.TryCreate(options.NttCpaasBaseUrl, UriKind.Absolute, out var uri) &&
        uri is { Scheme: "https", PathAndQuery: "/", Fragment: "", UserInfo: "" } &&
        !string.IsNullOrWhiteSpace(options.NttCpaasApiKey) &&
        !string.IsNullOrWhiteSpace(options.NttCpaasWebhookSecret) &&
        !string.IsNullOrWhiteSpace(options.NttCpaasWebsocketEndpointConfigId) &&
        Regex.IsMatch(options.NttCpaasNumber, @"\A\+?[0-9]+\z");

    /// <summary>履歴のキーに使える識別子だけを許可します。</summary>
    /// <param name="id">NT を付けた元通話の識別子。</param>
    /// <returns>NTT の履歴に使える場合は true。</returns>
    public static bool IsHistoryId(string id) => Regex.IsMatch(id, @"\ANT[a-zA-Z0-9_-]{1,128}\z");

    /// <summary>転送履歴から報告先を一人に絞れる場合に限り、個人設定と照合できる番号を返します。</summary>
    /// <param name="properties">認証済みの着信イベントのプロパティ。</param>
    /// <param name="people">着信時の個人設定。無効な設定は照合しません。</param>
    /// <returns>一意の登録番号、または履歴に一つだけある未登録番号。曖昧な場合は空。</returns>
    internal static string? ForwardedFrom(JsonElement properties, Person[] people)
    {
        if (!properties.TryGetProperty("forwardedFrom", out var history) || history.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var numbers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hop in history.EnumerateArray())
        {
            if (hop.ValueKind != JsonValueKind.Object || !hop.TryGetProperty("number", out var field) ||
                field.ValueKind != JsonValueKind.String || field.GetString()?.Trim() is not { Length: > 0 } value)
            {
                continue;
            }

            var number = SettingsService.NormalizeNumber(value[0] is '+' or '0' ? value : "+" + value);
            if (number != null)
            {
                numbers.Add(number);
            }
        }

        if (numbers.Count <= 1)
        {
            return numbers.SingleOrDefault();
        }

        var matches = people.Where(p => p.Enabled && numbers.Contains(p.Number)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Number : null;
    }

    /// <summary>国番号の先頭の + を除いて照合します。</summary>
    /// <param name="number">通知先の電話番号。</param>
    /// <returns>受電番号に一致する場合は true。</returns>
    internal bool Accepts(string number) => number.TrimStart('+') == options.NttCpaasNumber.TrimStart('+');

    /// <summary>通知用パスワードを照合します。</summary>
    /// <param name="header">通知の認証ヘッダー。</param>
    /// <returns>有効な契約の通知なら true。</returns>
    internal bool Authorized(string header) => Enabled && Equal(header, "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("phone:" + options.NttCpaasWebhookSecret)));

    /// <summary>接続要求が元の通話に対応するか調べます。</summary>
    /// <param name="id">元通話の履歴キー。</param>
    /// <param name="token">接続時に返された値。</param>
    /// <returns>照合できた場合は true。</returns>
    internal bool CanStream(string id, string token) => Enabled && IsHistoryId(id) && Equal(token, Token(id));

    /// <summary>案内後に WebSocket を通話へ追加します。</summary>
    /// <param name="id">元通話の履歴キー。</param>
    /// <param name="ct">処理の中止通知。</param>
    /// <returns>接続要求が完了するまでのタスク。</returns>
    internal Task Connect(string id, CancellationToken ct) => Send(
        id,
        "connect",
        new
        {
            callRequest = new
            {
                endpoint = new { type = "WEBSOCKET", websocketEndpointConfigId = options.NttCpaasWebsocketEndpointConfigId },
                customData = new { historyId = id, token = Token(id) },
            },
        },
        ct);

    /// <summary>設定したホストだけへ通話操作を送ります。</summary>
    /// <param name="id">元通話の履歴キー。</param>
    /// <param name="action">Calls API の操作名。</param>
    /// <param name="body">操作に必要な情報。</param>
    /// <param name="ct">処理の中止通知。</param>
    /// <returns>送信が完了するまでのタスク。</returns>
    internal async Task Send(string id, string action, object body, CancellationToken ct)
    {
        using var client = clients.CreateClient("NttCpaas");
        client.BaseAddress = new(options.NttCpaasBaseUrl);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("App", options.NttCpaasApiKey);
        using var response = await client.PostAsJsonAsync($"/calls/1/calls/{id[2..]}/{action}", body, ct);
        response.EnsureSuccessStatusCode();
    }

    private static bool Equal(string actual, string expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(actual), Encoding.UTF8.GetBytes(expected));

    private string Token(string id) => Convert.ToHexString(HMACSHA256.HashData(
        Encoding.UTF8.GetBytes(options.NttCpaasWebhookSecret), Encoding.UTF8.GetBytes(id)));
}
