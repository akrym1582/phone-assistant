using System.Text.Json;
using Azure.Core;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>音声と分析の接続先をそろえ、推論キーを他のサービスに渡さないようにします。</summary>
internal static class AzureInference
{
    /// <summary>資格情報を送る前に HTTPS と API のパスを確認します。</summary>
    /// <param name="options">直接接続先またはプロジェクト URL。</param>
    /// <returns>推論 API の基底 URL。</returns>
    internal static Uri Endpoint(PhoneOptions options)
    {
        var direct = !string.IsNullOrWhiteSpace(options.AzureOpenAIEndpoint);
        var url = direct ? options.AzureOpenAIEndpoint : options.FoundryProject;
        if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            (direct && !uri.AbsolutePath.EndsWith("/openai/v1/", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Azure OpenAI の HTTPS URL（末尾 /openai/v1/）または Foundry プロジェクトを確認してください。");
        }

        return direct ? uri : new Uri(uri, "/openai/v1/");
    }

    /// <summary>モデルは開始イベントで渡すため、接続 URL には付けません。</summary>
    /// <param name="options">Azure OpenAI の基底 URL。</param>
    /// <returns>Live の WebSocket 接続先。</returns>
    internal static Uri LiveEndpoint(PhoneOptions options) =>
        new UriBuilder(new Uri(Endpoint(options), "live/sessions")) { Scheme = "wss" }.Uri;

    /// <summary>キー指定時はトークン取得を省略します。</summary>
    /// <param name="options">推論設定。</param>
    /// <param name="credential">キー省略時の認証元。</param>
    /// <param name="ct">取得の中止。</param>
    /// <returns>認証ヘッダーの名前と値。</returns>
    internal static async Task<(string Name, string Value)> Header(PhoneOptions options, TokenCredential credential, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(options.AzureOpenAIApiKey))
        {
            if (string.IsNullOrWhiteSpace(options.AzureOpenAIEndpoint))
            {
                throw new InvalidOperationException("キー認証には AzureOpenAIEndpoint を指定してください。");
            }

            return ("api-key", options.AzureOpenAIApiKey);
        }

        var token = await credential.GetTokenAsync(new(["https://cognitiveservices.azure.com/.default"]), ct);
        return ("Authorization", $"Bearer {token.Token}");
    }

    /// <summary>プロジェクト未指定でも直接接続先と Responses 用のデプロイで分析・採点します。</summary>
    /// <param name="options">推論サービスの構成。</param>
    /// <param name="credential">キーを使わない場合の資格情報。</param>
    /// <param name="clients">リダイレクトを許可しない HTTP 接続。</param>
    /// <param name="instructions">評価規則。</param>
    /// <param name="input">命令と区別して渡す会話資料。</param>
    /// <param name="ct">通信の中断。</param>
    /// <returns>モデルが返した JSON 本文。</returns>
    internal static async Task<string> Respond(PhoneOptions options, TokenCredential credential, IHttpClientFactory clients, string instructions, string input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.ResponsesModel))
        {
            throw new InvalidOperationException("Phone__ResponsesModel に分析用デプロイ名を設定してください。");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Endpoint(options), "responses"));
        var header = await Header(options, credential, ct);
        request.Headers.Add(header.Name, header.Value);
        request.Content = JsonContent.Create(new
        {
            model = options.ResponsesModel,
            store = false,
            instructions,
            input,
            text = new { format = new { type = "json_object" } },
        });
        using var client = clients.CreateClient("AzureOpenAI");
        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return body.GetProperty("output").EnumerateArray().Last(o => o.Text("type") == "message")
            .GetProperty("content").EnumerateArray().First(o => o.Text("type") == "output_text").Text("text");
    }
}
