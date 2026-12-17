using PhoneAssistant.Repositories;

namespace PhoneAssistant.Models;

/// <summary>個別に利用開始する業務機能と監督者通知先をまとめます。</summary>
/// <param name="Version">競合検出用の版。</param>
/// <param name="Features">有効な機能。</param>
/// <param name="Languages">日本語以外の応対言語。</param>
/// <param name="Supervisor">監督者のメールアドレス。</param>
/// <param name="Department">共通受付部署。</param>
/// <param name="DelayMinutes">未対応の警告までの営業分数。</param>
/// <param name="RepeatHours">再入電の集計時間。</param>
/// <param name="Rubric">応対評価の追加基準。</param>
public sealed record CenterSettings(int Version, string[] Features, string[] Languages, string Supervisor, string Department, int DelayMinutes, int RepeatHours, string Rubric)
{
    /// <summary>Gets the team mailboxes. 部署 ID で監督者とは別の送信先を引きます。</summary>
    public Dictionary<string, string> DepartmentEmails { get; init; } = [];

    /// <summary>機能の利用可否を判定します。</summary>
    /// <param name="key">機能識別子。</param>
    /// <returns>管理者が有効にした場合は真。</returns>
    public bool Has(string key) => Features.Contains(key);

    /// <summary>未設定の環境は全機能を停止して開始します。</summary>
    /// <param name="records">設定ストア。</param>
    /// <param name="ct">読み込みの中止。</param>
    /// <returns>現在の業務設定。</returns>
    public static async Task<CenterSettings> Load(IRecords records, CancellationToken ct) =>
        await records.Read<CenterSettings>("center", "settings", ct) ?? new(0, [], [], string.Empty, string.Empty, 30, 24, string.Empty);
}
