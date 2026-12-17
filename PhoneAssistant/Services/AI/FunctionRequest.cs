namespace PhoneAssistant.Services;

/// <summary>
/// GPT-Live が実行を委任した一件の関数要求です。外部サービスを更新する前に、どの委任で何を要求されたかを追跡できます。
/// </summary>
/// <param name="Delegation">関数を要求した委任の識別子。</param>
/// <param name="CallId">委任内の関数呼び出しを区別する識別子。Twilio の CallSid とは別です。</param>
/// <param name="Name">実行する機能の名前。</param>
/// <param name="Arguments">機能に渡された JSON 引数。</param>
public sealed record FunctionRequest(string Delegation, string CallId, string Name, string Arguments);
