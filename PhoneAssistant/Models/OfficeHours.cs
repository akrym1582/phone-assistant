namespace PhoneAssistant.Models;

/// <summary>
/// 着信時に AI で受け付ける曜日と時間帯です。日付をまたぐ時間帯は営業を開始した曜日に属します。
/// </summary>
/// <param name="Days">営業する曜日の一覧。日曜日を 0 とします。</param>
/// <param name="Opens">指定タイムゾーンでの開始時刻。</param>
/// <param name="Closes">指定タイムゾーンでの終了時刻。開始時刻と等しい場合は終日営業です。</param>
/// <param name="TimeZone">曜日と時刻を計算するタイムゾーン名。日本では Asia/Tokyo を使います。</param>
public sealed record OfficeHours(int[] Days, TimeOnly Opens, TimeOnly Closes, string TimeZone);
