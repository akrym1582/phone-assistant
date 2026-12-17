using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>同意と重複の確認を通話側に集約し、回線固有の転送操作を分離します。</summary>
internal interface ITransferProvider
{
    /// <summary>回線の制約を追加し、個人設定で禁止された転送は許可しません。</summary>
    /// <param name="prompts">個人設定を適用した指示。</param>
    /// <param name="departments">着信時の転送先候補。</param>
    /// <returns>音声接続で使用する指示。</returns>
    Prompts Configure(Prompts prompts, Department[] departments);

    /// <summary>候補提示と転送直前に同じ条件で宛先を確認します。</summary>
    /// <param name="target">公開済みの部署。</param>
    /// <returns>この回線から接続できる場合は真。</returns>
    bool CanDial(Department target);

    /// <summary>発信前に永続化する回線固有の情報を補います。</summary>
    /// <param name="attempt">同意を確認した転送試行。</param>
    /// <returns>予約する試行。</returns>
    Transfer Prepare(Transfer attempt);

    /// <summary>保存時に回線固有の前提が変わっていないことを確認します。</summary>
    /// <param name="call">保存直前の通話。</param>
    /// <param name="publication">候補の提示に使用した公開版。</param>
    /// <returns>転送を予約できる場合は真。</returns>
    bool CanReserve(CallRecord call, Publication publication);

    /// <summary>予約を確保した後に一度だけ転送を開始します。</summary>
    /// <param name="call">着信の履歴キー。</param>
    /// <param name="attempt">保存済みの転送試行。</param>
    /// <param name="target">番号を解決した部署。</param>
    /// <param name="ct">委任の中止通知。</param>
    /// <returns>通話側が次に実行する処理。</returns>
    Task<TransferAction> Start(string call, Transfer attempt, Department target, CancellationToken ct);

    /// <summary>応対を終えた元の着信を切断します。</summary>
    /// <param name="call">着信の履歴キー。</param>
    /// <param name="ct">操作の中止通知。</param>
    /// <returns>回線への指示を待つタスク。</returns>
    Task Hangup(string call, CancellationToken ct);
}
