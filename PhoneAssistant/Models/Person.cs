namespace PhoneAssistant.Models;

/// <summary>転送元番号で選ぶ応対と報告先。</summary>
/// <param name="Name">本人の氏名。</param>
/// <param name="Number">転送前の着信番号。</param>
/// <param name="Email">報告先のみで利用するアドレス。</param>
/// <param name="Greeting">空なら共通の挨拶。</param>
/// <param name="Prompt">共通方針への追加指示。</param>
/// <param name="AllowQa">質問への回答を許可。</param>
/// <param name="AllowTransfer">部署照会と転送を許可。</param>
/// <param name="Notify">終了時に報告。</param>
/// <param name="Enabled">次の着信から利用。</param>
public sealed record Person(
    string Name,
    string Number,
    string Email,
    string Greeting,
    string Prompt,
    bool AllowQa,
    bool AllowTransfer,
    bool Notify,
    bool Enabled);
