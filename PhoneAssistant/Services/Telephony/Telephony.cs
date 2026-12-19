using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PhoneAssistant.Models;
using Twilio.Clients;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Security;
using Twilio.TwiML;
using Twilio.Types;
using Connect = Twilio.TwiML.Voice.Connect;
using Dial = Twilio.TwiML.Voice.Dial;
using Number = Twilio.TwiML.Voice.Number;
using Say = Twilio.TwiML.Voice.Say;

namespace PhoneAssistant.Services;

/// <summary>
/// このサービスが受け付ける Twilio 通話を確認し、着信、音声接続、転送を TwiML で指示します。公開 URL は Twilio と合意した値を使います。
/// </summary>
/// <param name="options">公開 URL、受電番号、署名と API の認証に使う設定。</param>
/// <param name="clients">通話更新用の HTTP クライアントを供給するファクトリ。</param>
public sealed class Telephony(PhoneOptions options, IHttpClientFactory? clients = null) : ITwilioUpdates
{
    /// <summary>
    /// Gets a value indicating whether the required Twilio settings are available.
    /// </summary>
    /// <remarks>
    /// Twilio と通信するための HTTPS URL と資格情報がそろっているかどうかを取得します。Web サーバーの起動自体はこれらが空でもできます。
    /// </remarks>
    public bool Configured => Uri.TryCreate(options.PublicOrigin, UriKind.Absolute, out var origin) &&
        origin.Scheme == "https" && origin.AbsolutePath == "/" && origin.Query.Length == 0 && origin.Fragment.Length == 0
        && !string.IsNullOrWhiteSpace(options.TwilioAuthToken) && !string.IsNullOrWhiteSpace(options.TwilioAccountSid)
        && !string.IsNullOrWhiteSpace(options.TwilioNumber);

    /// <summary>Gets a value indicating whether WebRTC 受電を有効にします。</summary>
    internal bool Browser => options.TwilioWebRtcEnabled;

    /// <summary>
    /// 履歴や保存キーに使ってよい Twilio 通話識別子かを調べます。署名やアカウント照合は別途必要です。
    /// </summary>
    /// <param name="value">通知やルートに含まれる識別子。</param>
    /// <returns>CallSid の形式を満たす場合は true。</returns>
    public static bool IsCallId(string? value) => value is not null && Regex.IsMatch(value, @"^CA[a-fA-F0-9]{32}$");

    /// <summary>
    /// コールバックの場所を Twilio に渡す公開 URL にします。リバースプロキシの内側にしか見えないホスト名は使いません。
    /// </summary>
    /// <param name="path">先頭にスラッシュを付けたパス。必要ならクエリを含めます。</param>
    /// <returns>Twilio から到達できる公開 URL。</returns>
    public string Url(string path) => options.PublicOrigin.TrimEnd('/') + path;

    /// <summary>
    /// 署名を使って、通知が公開 URL に対して Twilio から送られたことを確認します。WebSocket の開始要求にも同じ確認が必要です。
    /// </summary>
    /// <param name="request">署名ヘッダーとリクエスト先を含む HTTP 要求。</param>
    /// <param name="form">Twilio が署名対象に含めたフォーム値。WebSocket では空です。</param>
    /// <returns>署名と URL の照合に成功した場合は true。</returns>
    public bool Validate(HttpRequest request, Dictionary<string, string> form)
    {
        if (!Configured || !request.Headers.TryGetValue("X-Twilio-Signature", out var signature))
        {
            return false;
        }

        var publicUrl = Url(request.PathBase + request.Path + request.QueryString);
        var validator = new RequestValidator(options.TwilioAuthToken);
        return validator.Validate(publicUrl, form, signature!)
            || (request.HttpContext.WebSockets.IsWebSocketRequest && validator.Validate(publicUrl + "/", form, signature!));
    }

    /// <summary>
    /// 通知を送ったアカウントと着信先が、このアプリに割り当てた受電番号に対応するか調べます。
    /// </summary>
    /// <param name="account">着信通知に含まれる Twilio アカウント。</param>
    /// <param name="number">通知に含まれる着信先の番号。</param>
    /// <returns>アカウントと着信先の両方が設定に一致する場合は true。</returns>
    public bool Accepts(string account, string number) =>
        account == options.TwilioAccountSid && SettingsService.NormalizeNumber(options.TwilioNumber) is { } expected && number == expected;

    /// <summary>
    /// 通話更新や WebSocket に現れるアカウントが、このアプリの受電番号を管理するアカウントか確認します。
    /// </summary>
    /// <param name="account">Twilio から通知されたアカウント。</param>
    /// <returns>設定済みのアカウントに一致する場合は true。</returns>
    public bool Owns(string account) => account == options.TwilioAccountSid;

    /// <summary>
    /// 音声接続を元の通話に結びつける照合値を生成します。識別子だけが分かっていても、この値を秘密情報なしに生成できません。
    /// </summary>
    /// <param name="call">ストリームを許可する元の着信の CallSid。</param>
    /// <returns>Twilio のストリーム開始時に返してもらう照合トークン。</returns>
    public string StreamToken(string call) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.TwilioAuthToken), Encoding.UTF8.GetBytes(call)));

    /// <summary>
    /// 開始イベントの照合値が対象通話用のものか確認します。比較にかかる時間から値を推測されにくい方法で判定します。
    /// </summary>
    /// <param name="call">開始イベントが関連付けようとする CallSid。</param>
    /// <param name="presented">Twilio が返した照合トークン。</param>
    /// <returns>対象通話のトークンに一致する場合は true。</returns>
    public bool CanStream(string call, string presented) => CryptographicOperations.FixedTimeEquals(
        Encoding.ASCII.GetBytes(StreamToken(call)), Encoding.ASCII.GetBytes(presented));

    /// <summary>
    /// 必要なら案内を読み上げてから、Twilio に AI との双方向ストリームを開かせます。初回着信と転送からの復帰の両方で使います。
    /// </summary>
    /// <param name="id">元の着信の CallSid。</param>
    /// <param name="notice">接続前に読み上げる案内。不要なら空にします。</param>
    /// <param name="ticket">再接続を有効にした通話だけで使う一回限りの受付情報。</param>
    /// <returns>Twilio へ返す音声接続用 TwiML。</returns>
    public VoiceResponse Stream(string id, string? notice, TwilioLink? ticket = null)
    {
        var response = new VoiceResponse();
        if (!string.IsNullOrWhiteSpace(notice))
        {
            response.Say(notice, language: Say.LanguageEnum.JaJp);
        }

        var stream = new Twilio.TwiML.Voice.Stream(url: new UriBuilder(Url("/twilio/media")) { Scheme = "wss", Port = -1 }.Uri.AbsoluteUri);
        stream.Parameter("token", StreamToken(ticket?.Key(id) ?? id));
        var connect = new Connect();
        connect.Append(stream);
        response.Append(connect);
        if (ticket != null)
        {
            response.Redirect(new Uri(Url($"/twilio/recover?attempt={ticket.Attempt}")), Twilio.Http.HttpMethod.Post);
        }

        return response;
    }

    /// <summary>
    /// 確認済みの部署を呼び出し、応答や不通結果を元の着信と転送試行に結びつける TwiML を作ります。
    /// </summary>
    /// <param name="call">元の着信の CallSid。</param>
    /// <param name="transfer">宛先と試行識別子が確定した転送の記録。</param>
    /// <returns>部署の呼び出しとコールバックを指定した TwiML。</returns>
    public VoiceResponse Dial(string call, Transfer transfer)
    {
        var response = new VoiceResponse();
        var dial = new Dial(
            action: new Uri(Url($"/twilio/dial-result?attempt={Uri.EscapeDataString(transfer.Id)}")),
            method: Twilio.Http.HttpMethod.Post,
            timeout: 20,
            answerOnBridge: true);
        var callback = new Uri(Url($"/twilio/dial-status?call={Uri.EscapeDataString(call)}&attempt={Uri.EscapeDataString(transfer.Id)}"));
        if (transfer.WebIdentity is { } identity)
        {
            dial.Append(new Twilio.TwiML.Voice.Client(identity, statusCallbackEvent: [Twilio.TwiML.Voice.Client.EventEnum.Answered], statusCallback: callback, statusCallbackMethod: Twilio.Http.HttpMethod.Post));
        }
        else
        {
            dial.Append(new Number(transfer.Number, statusCallbackEvent: [Number.EventEnum.Answered], statusCallback: callback, statusCallbackMethod: Twilio.Http.HttpMethod.Post));
        }

        response.Append(dial);
        return response;
    }

    /// <inheritdoc/>
    public async Task Update(string call, VoiceResponse response, CancellationToken ct)
    {
        using var transport = clients?.CreateClient("Twilio") ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        transport.Timeout = TimeSpan.FromSeconds(8);
        var client = new TwilioRestClient(
            options.TwilioAccountSid,
            options.TwilioAuthToken,
            httpClient: new Twilio.Http.SystemNetHttpClient(transport));

        // SDK の更新メソッドは中止トークンを取らないため、この要求専用のクライアントで伝播します。
        using var registration = ct.Register(transport.CancelPendingRequests);
        ct.ThrowIfCancellationRequested();
        await CallResource.UpdateAsync(call, twiml: new Twiml(response.ToString()), client: client);
    }

    /// <summary>自局番号を除外します。</summary>
    /// <param name="number">正規化済み番号。</param>
    /// <returns>自局番号なら真。</returns>
    internal bool Self(string number) => SettingsService.NormalizeNumber(options.TwilioNumber) == number;

    /// <summary>終了通知を受け取れなかった場合に Twilio の親通話だけを読み取ります。</summary>
    /// <param name="call">着信の識別子。</param>
    /// <param name="ct">監視処理の期限。</param>
    /// <returns>設定したアカウントの通話が終話済みなら真。</returns>
    internal async Task<bool> Finished(string call, CancellationToken ct)
    {
        if (!Configured || !IsCallId(call))
        {
            return false;
        }

        using var transport = clients!.CreateClient("Twilio");
        transport.Timeout = TimeSpan.FromSeconds(5);
        var account = options.TwilioAccountSid;
        var url = $"https://api.twilio.com/2010-04-01/Accounts/{Uri.EscapeDataString(account)}/Calls/{call}.json";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account}:{options.TwilioAuthToken}")));
        using var response = await transport.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
        return data.Text("sid") == call && data.Text("account_sid") == account &&
            data.Text("status") is "completed" or "busy" or "failed" or "no-answer" or "canceled";
    }
}
