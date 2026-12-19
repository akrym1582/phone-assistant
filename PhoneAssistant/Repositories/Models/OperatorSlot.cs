namespace PhoneAssistant.Models;

/// <summary>同一担当者が同時に別の着信を取らないよう排他制御します。</summary>
/// <param name="Attempt">確保対象の試行。</param>
/// <param name="Expires">取得先で障害が起きた場合の解放期限。</param>
/// <param name="Call">受電権解放後も接続中かを照合する履歴キー。</param>
internal sealed record OperatorSlot(string Attempt, DateTimeOffset Expires, string? Call = null);
