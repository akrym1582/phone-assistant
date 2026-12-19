using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>両事業者の着信に同じ公開版の番号制限と営業時間を適用します。</summary>
internal static class Reception
{
    /// <summary>担当者の会話を録音し得る着信では事前にその旨を通知します。</summary>
    /// <param name="settings">着信時の公開設定。</param>
    /// <param name="record">着信時に保存先を含めて確定した録音の有無。</param>
    /// <param name="browser">当該回線の WebRTC 設定。</param>
    /// <returns>回線へ送る案内。</returns>
    internal static string Notice(SettingsInput settings, bool record, bool browser) =>
        !record ? "AIが応答します。" : browser && settings.Departments.Any(d => d.Enabled && d.WebReception)
            ? settings.Notice + "担当者におつなぎした場合、その会話も録音します。" : settings.Notice;

    /// <summary>登録番号を正規化し、同じ着信に複数の規則が適用されるのを防ぎます。</summary>
    /// <param name="settings">公開候補。</param>
    /// <returns>番号を国際形式にそろえた設定。</returns>
    internal static SettingsInput Validate(SettingsInput settings)
    {
        if (settings.Closures is null || settings.Closures.Any(c => c is null || c.Start == default || c.End < c.Start))
        {
            throw new FormatException("休業日の開始日と終了日を確認してください。");
        }

        var periods = settings.Closures.OrderBy(c => c.Start).ToArray();
        if (periods.Zip(periods.Skip(1)).Any(pair => pair.First.End >= pair.Second.Start))
        {
            throw new FormatException("休業期間が重複しています。");
        }

        var seen = new HashSet<string>();
        string Normalize(string value)
        {
            var number = SettingsService.NormalizeNumber(value);
            if (number is null || !seen.Add(number))
            {
                throw new FormatException("許可・拒否リストの番号形式と重複を確認してください。");
            }

            return number;
        }

        return settings with
        {
            AllowedNumbers = [.. (settings.AllowedNumbers ?? []).Select(Normalize)],
            BlockedNumbers = [.. (settings.BlockedNumbers ?? []).Select(Normalize)],
            Closures = periods,
        };
    }

    /// <summary>NTT の国番号付き数字列と国内表記の両方を照合します。</summary>
    /// <param name="settings">着信時の設定。</param>
    /// <param name="from">発信者番号。</param>
    /// <returns>拒否すべき場合は真。</returns>
    internal static bool Blocked(SettingsInput settings, string from)
    {
        var number = SettingsService.NormalizeNumber(from) ?? SettingsService.NormalizeNumber("+" + from);
        return settings.BlockedNumbers.Contains(number) ||
            (settings.AllowedNumbers.Length > 0 && !settings.AllowedNumbers.Contains(number));
    }

    /// <summary>拒否した着信は履歴だけを残します。</summary>
    /// <param name="call">元の着信。</param>
    /// <returns>録音、分析、報告を終了した履歴。</returns>
    internal static CallRecord Reject(CallRecord call) => call.Ended.HasValue ? call : call with
    {
        Ended = DateTimeOffset.UtcNow,
        Status = "blocked",
        RecordingReady = true,
        AnalysisState = null,
        MailState = null,
    };

    /// <summary>着信時の現地日付で案内と履歴上の結果を決めます。</summary>
    /// <param name="publication">着信時の公開版。</param>
    /// <param name="started">元の着信時刻。</param>
    /// <returns>受付可能なら空、それ以外は案内と結果。</returns>
    internal static (string Status, string Message)? Closed(Publication publication, DateTimeOffset started)
    {
        if (string.IsNullOrEmpty(publication.AgentVersion))
        {
            return ("unavailable", "現在お電話に応答できません。");
        }

        var settings = publication.Settings;
        var local = TimeZoneInfo.ConvertTime(started, TimeZoneInfo.FindSystemTimeZoneById(settings.Hours.TimeZone));
        var date = DateOnly.FromDateTime(local.DateTime);
        if (settings.Closures.FirstOrDefault(c => c.Start <= date && date <= c.End) is { } closure)
        {
            return ("holiday", string.IsNullOrWhiteSpace(closure.Message) ? settings.ClosedMessage : closure.Message);
        }

        return SettingsService.IsOpen(settings.Hours, started) ? null : ("after_hours", settings.ClosedMessage);
    }
}
