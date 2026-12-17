using System.Security.Cryptography;
using System.Text.Json;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>本人確認の判定を AI に委ねず、転送前に判明していた情報を出典とともに返します。</summary>
/// <param name="Attempt">表示対象の転送試行。</param>
/// <param name="Department">転送先の部署名。</param>
/// <param name="Purpose">転送時の用件。</param>
/// <param name="Reason">転送を開始した理由。</param>
/// <param name="Knowledge">応対中に参照したナレッジ識別子。</param>
/// <param name="Sources">転送直前の話者別原文。要点はこの配列内の位置を参照します。</param>
/// <param name="Heard">発信者が申告した情報。</param>
/// <param name="Guidance">案内済みの情報。</param>
/// <param name="Corrections">発信者による訂正。</param>
/// <param name="Pending">未確認事項。</param>
/// <param name="Analyzed">要点を AI が選択した場合は真。</param>
public sealed record HandoffBrief(
    string Attempt, string Department, string Purpose, string Reason, string[] Knowledge, Transcript[] Sources,
    int[] Heard, int[] Guidance, int[] Corrections, int[] Pending, bool Analyzed)
{
    private static readonly string[] Topics =
    [
        "カード紛失", "利用停止", "紛失", "見積もり", "見積", "契約変更", "解約", "請求", "支払い", "返品", "交換",
        "納期", "在庫", "配送", "予約変更", "予約", "注文", "不具合", "障害", "折り返し", "営業時間",
    ];

    /// <summary>未受話の利用者へは固定の用件名だけを通知します。</summary>
    /// <param name="purpose">氏名・連絡先を含む可能性のある用件。</param>
    /// <returns>自由記述を含まない見出し。</returns>
    internal static string Headline(string purpose) =>
        Topics.FirstOrDefault(word => purpose.Contains(word, StringComparison.Ordinal)) ?? "担当者へのご相談";

    /// <summary>応答後の会話は要点の生成対象から除きます。</summary>
    /// <param name="call">進行中の履歴。</param>
    /// <param name="attempt">現在の転送。</param>
    /// <returns>転送前の出典発話。</returns>
    internal static Transcript[] SourcesFor(CallRecord call, Transfer attempt) =>
        [.. call.Transcripts.Where(x => x.At <= attempt.Started && !string.IsNullOrWhiteSpace(x.Text)).OrderBy(x => x.At).TakeLast(18)];

    /// <summary>転送の変更や遅れて確定した発話を識別する版を生成します。</summary>
    /// <param name="call">進行中の履歴。</param>
    /// <param name="attempt">現在の転送。</param>
    /// <param name="sources">推論の出典。</param>
    /// <returns>保存結果との照合に使う指紋。</returns>
    internal static string Version(CallRecord call, Transfer attempt, Transcript[] sources) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { call.Id, call.PublicationId, Attempt = attempt.Id, attempt.DepartmentId, sources })));

    /// <summary>AI 出力を発話番号と話者で検証し、未取得の場合は直近の申告と案内を提示します。</summary>
    /// <param name="call">権限を確認した通話。</param>
    /// <param name="attempt">応答中の転送。</param>
    /// <param name="department">現在の転送先部署。</param>
    /// <param name="stored">要点の抽出結果。</param>
    /// <returns>発話の範囲と話者を検証した担当者向け資料。</returns>
    internal static HandoffBrief Create(CallRecord call, Transfer attempt, Department department, HandoffSummary? stored)
    {
        var sources = SourcesFor(call, attempt);
        var selection = stored != null && stored.Version == Version(call, attempt, sources) ? stored.Selection : null;
        return new(
            attempt.Id,
            department.Name,
            attempt.Purpose,
            attempt.Delegation switch { "fallback" => "AI 応対障害", "manual" => "ライブ監視からの引き取り", _ => "発信者の転送希望" },
            call.KnowledgeIds,
            sources,
            Select(selection?.Heard, "caller", true),
            Select(selection?.Guidance, "assistant", true),
            Select(selection?.Corrections, "caller"),
            Select(selection?.Pending, null),
            selection != null);

        int[] Select(int[]? indexes, string? speaker, bool fallback = false)
        {
            var valid = (indexes ?? []).Where(i => i >= 0 && i < sources.Length && (speaker == null || sources[i].Speaker == speaker))
                .Distinct().Order().TakeLast(3).ToArray();
            return valid.Length == 0 && fallback
                ? [.. Enumerable.Range(0, sources.Length).Where(i => sources[i].Speaker == speaker).TakeLast(2)] : valid;
        }
    }
}
