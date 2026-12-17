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
}
