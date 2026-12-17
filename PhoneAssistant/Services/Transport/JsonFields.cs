using System.Text.Json;

namespace PhoneAssistant.Services;

/// <summary>
/// Twilio と AzureLive で値が文字列として届く場合や、省略される場合を同じ方法で扱うための読み取り補助です。
/// </summary>
public static class JsonFields
{
    /// <summary>
    /// イベントの種類や識別子を文字列として読み取ります。未定義のイベントを振り分ける場合も、欠落を空の値として扱えます。
    /// </summary>
    /// <param name="value">受信した JSON の対象オブジェクト。</param>
    /// <param name="name">取り出すフィールド名。</param>
    /// <returns>フィールドの文字列表現。フィールドがなければ空文字列です。</returns>
    public static string Text(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field.ToString() : string.Empty;

    /// <summary>
    /// 時刻やサンプルレートを、実行環境の言語設定によらず整数として取り出します。
    /// </summary>
    /// <param name="value">受信した JSON の対象オブジェクト。</param>
    /// <param name="name">取り出すフィールド名。</param>
    /// <param name="fallback">値がないか整数でない場合に採用する値。</param>
    /// <returns>読み取った整数、または代替値。</returns>
    public static int Integer(this JsonElement value, string name, int fallback = 0) =>
        int.TryParse(value.Text(name), System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : fallback;
}
