namespace PhoneAssistant.Services;

/// <summary>確定した失敗と応答を失った発信を区別し、二重発信を防ぎます。</summary>
internal enum TransferAction
{
    /// <summary>回線からの結果通知を待ちます。</summary>
    Dialing,

    /// <summary>音声停止後に会議から発信します。</summary>
    Conference,

    /// <summary>ブラウザーで受電します。</summary>
    Web,

    /// <summary>発信が拒否されました。</summary>
    Failed,

    /// <summary>結果が確定するまで再発信を禁止します。</summary>
    Uncertain,
}
