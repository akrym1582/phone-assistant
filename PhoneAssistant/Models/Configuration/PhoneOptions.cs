namespace PhoneAssistant.Models;

/// <summary>
/// 環境ごとに変わる接続先と起動設定をまとめます。運用環境では秘密値を Key Vault から注入し、部署や営業時間など通話ごとの設定は管理画面から公開します。
/// </summary>
public sealed partial class PhoneOptions
{
    /// <summary>Gets the EmailSender value.</summary>
    /// <remarks>Graph で使う送信元。空の場合は報告先本人のメールボックスを使います。</remarks>
    public string EmailSender { get; init; } = string.Empty;

    /// <summary>
    /// Gets or sets the public HTTPS origin registered with Twilio.
    /// </summary>
    /// <remarks>
    /// Twilio に登録した公開 HTTPS オリジンを取得または設定します。署名は URL にも結びつくため、内部のサーバー名やポートに置き換えると正しい通知でも拒否されます。
    /// </remarks>
    public string PublicOrigin { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Twilio account that owns the inbound number.
    /// </summary>
    /// <remarks>
    /// 受電番号を所有する Twilio アカウントの識別子を取得または設定します。別アカウントの通知を受け入れないためにも使います。
    /// </remarks>
    public string TwilioAccountSid { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the secret used for Twilio signatures and API access.
    /// </summary>
    /// <remarks>
    /// Twilio の署名検証と通話更新に使う秘密値を取得または設定します。値はログや設定例へ書き出さないでください。
    /// </remarks>
    public string TwilioAuthToken { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the inbound telephone number in domestic or E.164 format.
    /// </summary>
    /// <remarks>
    /// このアプリが受け付ける着信先を国内形式または E.164 形式で取得または設定します。部署の転送先番号とは別に管理します。
    /// </remarks>
    public string TwilioNumber { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether Twilio reconnects media. 元の通話が続く間だけ再接続します。</summary>
    public bool TwilioRecoveryEnabled { get; set; } = true;

    /// <summary>Gets or sets the AzureOpenAIEndpoint setting.</summary>
    /// <remarks>Azure OpenAI の /openai/v1/ URL を指定します。音声と分析で共用します。</remarks>
    public string AzureOpenAIEndpoint { get; set; } = string.Empty;

    /// <summary>Gets or sets the AzureOpenAIApiKey setting.</summary>
    /// <remarks>Azure OpenAI の推論専用キーです。空なら Entra 認証を使います。</remarks>
    public string AzureOpenAIApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the ManagedIdentityClientId setting.</summary>
    /// <remarks>ユーザー割り当て ID のクライアント ID です。空なら既定の認証を使います。</remarks>
    public string ManagedIdentityClientId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the deployment name for live audio.
    /// </summary>
    /// <remarks>
    /// 通話中の音声入出力を担当する GPT-Live モデルのデプロイ名を取得または設定します。Azure 上で自分が割り当てたデプロイ名を指定します。
    /// </remarks>
    public string LiveModel { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the deployment name for delegated responses.
    /// </summary>
    /// <remarks>
    /// ナレッジ検索や転送先の判断を引き受ける Responses モデルのデプロイ名を取得または設定します。
    /// </remarks>
    public string ResponsesModel { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the voice used for spoken responses.
    /// </summary>
    /// <remarks>
    /// GPT-Live が読み上げに使う話者の名前を取得または設定します。指定できる値はデプロイ先の音声モデルに従います。
    /// </remarks>
    public string Voice { get; set; } = "marin";

    /// <summary>
    /// Gets or sets the endpoint that stores settings and call history.
    /// </summary>
    /// <remarks>
    /// 履歴と設定を保存する Cosmos DB のエンドポイントを取得または設定します。空の場合はローカルのファイル保存を使います。
    /// </remarks>
    public string CosmosEndpoint { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the database for settings and calls.
    /// </summary>
    /// <remarks>
    /// 設定と通話履歴を置く Cosmos DB データベース名を取得または設定します。インフラ側で作成した名前と合わせます。
    /// </remarks>
    public string CosmosDatabase { get; set; } = "phone";

    /// <summary>
    /// Gets or sets the Blob Storage service endpoint.
    /// </summary>
    /// <remarks>
    /// 録音チャンクの格納先である Azure Storage のサービス URL を取得または設定します。空の場合は録音を停止し、文字起こしはローカルへ保存します。
    /// </remarks>
    public string BlobEndpoint { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the private container for recordings and transcript fragments.
    /// </summary>
    /// <remarks>
    /// 録音と文字起こしの断片を置く非公開コンテナー名を取得または設定します。音声は管理 API の認証を経由して配信します。
    /// </remarks>
    public string BlobContainer { get; set; } = "recordings";

    /// <summary>
    /// Gets or sets the Speech resource endpoint for operator transcription.
    /// </summary>
    /// <remarks>担当者区間の終話後の文字起こしに使う Speech リソースの HTTPS URL。未設定なら担当者区間の文字起こしを記録欠落とし、録音は保持します。</remarks>
    public string OperatorSpeechEndpoint { get; set; } = string.Empty;

    /// <summary>Gets or sets the Speech REST version. 終話後の高速認識で使う日付です。</summary>
    public string OperatorSpeechApiVersion { get; set; } = "2025-10-15";

    /// <summary>
    /// Gets or sets the Microsoft Entra tenant identifier.
    /// </summary>
    /// <remarks>
    /// 社内アカウントを管理する Microsoft Entra テナントの識別子を取得または設定します。
    /// </remarks>
    public string EntraTenantId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the application identifier for admin sign-in.
    /// </summary>
    /// <remarks>
    /// 管理画面のサインインに使う Entra アプリ登録のクライアント ID を取得または設定します。
    /// </remarks>
    public string EntraClientId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the credential used by the server to exchange authorization codes.
    /// </summary>
    /// <remarks>
    /// サーバーが Entra の認可コードを交換する際の秘密値を取得または設定します。これはブラウザーへ渡す値ではありません。
    /// </remarks>
    public string EntraClientSecret { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the development host starts Vite automatically.
    /// </summary>
    /// <remarks>
    /// 開発環境で ASP.NET Core の起動に合わせて Vite を立ち上げるかどうかを取得または設定します。
    /// </remarks>
    public bool LaunchVite { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether lost media can be restored. 既定は有効です。共有ストレージがない NTT 環境では無効にします。</summary>
    public bool NttCpaasRecoveryEnabled { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether NTT phone transfers are enabled. 既定は有効です。外線転送を使わない環境では明示的に無効にします。</summary>
    public bool NttCpaasTransferEnabled { get; set; } = true;

    /// <summary>Gets or sets the NTT CPaaS ApiKey.</summary>
    /// <remarks>Calls API へ送る秘密値です。App 接頭辞は付けません。</remarks>
    public string NttCpaasApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the NTT CPaaS BaseUrl.</summary>
    /// <remarks>契約先の HTTPS オリジンです。通知内の URL へ資格情報を転送しません。</remarks>
    public string NttCpaasBaseUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the NTT CPaaS Number.</summary>
    /// <remarks>国内形式または国番号付きの電話番号です。</remarks>
    public string NttCpaasNumber { get; set; } = string.Empty;

    /// <summary>Gets or sets the NTT CPaaS WebhookSecret.</summary>
    /// <remarks>通知の Basic 認証に使用する専用パスワードです。</remarks>
    public string NttCpaasWebhookSecret { get; set; } = string.Empty;

    /// <summary>Gets or sets the NTT CPaaS WebsocketEndpointConfigId.</summary>
    /// <remarks>8 kHz で登録した WebSocket エンドポイントの ID です。</remarks>
    public string NttCpaasWebsocketEndpointConfigId { get; set; } = string.Empty;

    /// <summary>Gets a value indicating whether console conversation replaces incoming calls.</summary>
    /// <remarks>両方の電話サービスの秘密値が空の場合に限り、端末から会話を開始できます。</remarks>
    public bool ConsoleMode => string.IsNullOrWhiteSpace(TwilioAuthToken) && string.IsNullOrWhiteSpace(NttCpaasApiKey);

    /// <summary>Gets a value indicating whether 録音用の Blob 保存先が指定されているかどうか。</summary>
    internal bool RecordingConfigured => !string.IsNullOrWhiteSpace(BlobEndpoint) && !string.IsNullOrWhiteSpace(BlobContainer);

    /// <summary>Gets a value indicating whether NTT 音声を共有ストレージで安全に再追加できる設定かどうか。</summary>
    internal bool NttRecoveryReady => NttCpaasRecoveryEnabled && RecordingConfigured &&
        !string.IsNullOrWhiteSpace(CosmosEndpoint) && !string.IsNullOrWhiteSpace(CosmosDatabase);
}
