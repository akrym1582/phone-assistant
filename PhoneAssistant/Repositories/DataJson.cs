using System.Text.Json;

namespace PhoneAssistant.Repositories;

/// <summary>
/// 保存文書、通信、復元データで同じ JSON 表現を使うための設定です。項目名の付け方を統一すると、別の環境で保存した記録も読み直せます。
/// </summary>
public static class DataJson
{
    /// <summary>
    /// Gets the shared JSON serialization rules.
    /// </summary>
    /// <remarks>
    /// Web 向けの JSON 設定を取得します。利用者ごとに設定を変更せず、共有の変換規則として使います。
    /// </remarks>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web);
}
