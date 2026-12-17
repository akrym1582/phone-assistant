using System.Text;
using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>発言は分類の入力だけに使い、原文や自由入力の検索語を候補へ転記しません。</summary>
internal static class ProposalAnalysis
{
    private static readonly Dictionary<string, string[]> Topics = new()
    {
        ["営業時間"] = ["営業時間", "営業日", "何時まで", "何時から", "定休日", "休業日", "開店時間", "business hours", "opening hours", "营业时间", "영업시간"],
        ["駐車場"] = ["駐車", "パーキング", "parking", "停车", "주차"],
        ["店舗へのアクセス"] = ["最寄り駅", "アクセス", "行き方", "所在地", "directions", "位置", "찾아가는"],
        ["カード紛失"] = ["カード紛失", "カードを紛失", "カードをなく", "lost card", "丢卡", "카드 분실"],
        ["送料"] = ["送料", "配送料", "shipping fee", "运费", "배송비"],
        ["配送時期"] = ["いつ届", "納期", "配送日", "delivery date", "交货期", "납기"],
        ["返金"] = ["返金", "refund", "退款", "환불"],
        ["返品"] = ["返品", "return policy", "退货", "반품"],
        ["請求書"] = ["請求書", "invoice", "发票", "청구서"],
        ["支払方法"] = ["支払い方法", "支払方法", "決済方法", "payment method", "支付方式", "결제"],
        ["料金"] = ["費用", "値段", "料金", "価格", "price", "cost", "费用", "요금"],
        ["予約変更"] = ["予約変更", "予約を変更", "予約の変更", "reschedule", "更改预约", "예약 변경"],
        ["予約"] = ["予約", "reservation", "预约", "예약"],
        ["住所変更"] = ["住所変更", "住所の変更", "住所を変更", "change address", "变更地址", "주소 변경"],
        ["解約"] = ["解約", "退会", "キャンセル", "cancel", "取消", "해지"],
        ["契約更新"] = ["契約更新", "契約の更新", "更新手続", "renewal", "续约", "갱신"],
        ["本人確認"] = ["本人確認", "身分証", "identity verification", "身份验证", "본인 확인"],
        ["ログイン"] = ["ログイン", "パスワード", "login", "password", "登录", "로그인"],
    };

    /// <summary>表記差は定型語にまとめ、独自の用語は公開済み質問への一致だけを許可します。</summary>
    /// <param name="text">分類する発話または照会。</param>
    /// <param name="knowledge">着信時の資料。</param>
    /// <returns>匿名化した質問。安全な見出しがない場合は空。</returns>
    internal static string Intent(string text, Knowledge[] knowledge)
    {
        var value = text.Normalize(NormalizationForm.FormKC);
        foreach (var pair in Topics)
        {
            if (Contains(value, pair.Value))
            {
                return pair.Key + "について教えてください";
            }
        }

        return knowledge.FirstOrDefault(k => k.Question.Length is >= 3 and <= 100 &&
            value.Contains(k.Question, StringComparison.OrdinalIgnoreCase))?.Question ?? string.Empty;
    }

    /// <summary>対象外の履歴は空を返し、問題のない通話も公開前後の分母として残します。</summary>
    /// <param name="call">終話した実通話。</param>
    /// <param name="publication">着信時に使用した公開版。</param>
    /// <param name="insight">有効期限内の終話分析。</param>
    /// <param name="now">集計時刻。</param>
    /// <returns>原文を含まない分類結果。</returns>
    internal static ProposalSource? Extract(CallRecord call, Publication publication, CallInsights? insight, DateTimeOffset now)
    {
        var expires = call.Started.AddDays(Math.Min(30, call.RetentionDays));
        if (call.Ended == null || !call.Record || expires <= now || !CallProviders.IsCallId(call.Id) ||
            publication.Id != call.PublicationId ||
            publication.Settings.People.Any(p => p.Enabled && p.Number == call.ForwardedFrom && !p.AllowQa))
        {
            return null;
        }

        var lines = call.Transcripts.OrderBy(t => t.At).ToArray();
        var callers = lines.Where(t => t.Speaker == "caller").ToArray();
        if (callers.Length == 0)
        {
            return null;
        }

        var language = Language(insight?.Language, callers[0].Text);
        var department = call.Transfers.LastOrDefault()?.DepartmentId ?? "共通";
        var tagged = callers.Select(t => (Line: t, Topic: Intent(t.Text, publication.Knowledge))).ToArray();
        var gaps = (insight?.Gaps ?? []).Select(q => Intent(q, publication.Knowledge)).ToHashSet(StringComparer.Ordinal);
        var searches = call.KnowledgeSearches.Where(s => s.PublicationId == publication.Id).ToArray();
        var topics = tagged.Select(t => t.Topic).Concat(searches.Select(s => s.Intent)).Where(t => t.Length > 0).Distinct();
        var facts = new List<ProposalFact>();
        foreach (var topic in topics)
        {
            var queries = searches.Where(s => s.Intent == topic).ToArray();
            var utterances = tagged.Where(t => t.Topic == topic).Select(t => t.Line).ToArray();
            var at = utterances.FirstOrDefault()?.At ?? queries.First().At;
            var end = tagged.FirstOrDefault(t => t.Line.At > at && t.Topic.Length > 0 && t.Topic != topic).Line?.At;
            var context = lines.Where(t => t.At >= at && (end == null || t.At < end)).ToArray();
            var replies = context.Where(t => t.Speaker is "assistant" or "operator").Select(t => t.Text).ToArray();
            var reasons = new List<string>();
            if (replies.Any(t => Contains(t, "担当者による本人確認", "有人対応が必須", "担当者のみ", "本人確認が必要", "窓口でのみ", "must verify your identity")))
            {
                reasons.Add("有人必須");
            }
            else
            {
                if (gaps.Contains(topic) || replies.Any(t => Contains(t, "お答えでき", "わかりません", "分かりません", "資料がありません", "確認できません", "don't know", "无法回答", "모르겠습니다")))
                {
                    reasons.Add("未回答");
                }

                if (queries.Any(q => q.Candidates.Length == 0))
                {
                    reasons.Add("検索該当なし");
                }

                if (utterances.Length > 1 && replies.Length > 0 && context.Any(t => t.Speaker == "assistant" && t.At < utterances[^1].At))
                {
                    reasons.Add("反復");
                }

                if (replies.Any(t => Contains(t, "訂正", "誤って案内", "誤案内", "間違いでした", "ご案内に誤り", "correction", "更正", "정정")))
                {
                    reasons.Add("回答訂正");
                }

                if (context.Any(t => Contains(t.Text, "矛盾", "先ほどと違", "先ほどの回答と違", "さっきと違", "contradict", "前后不一", "모순")))
                {
                    reasons.Add("回答矛盾");
                }

                if (call.Transfers.Any(t => t.Answered != null) && context.Any(t => t.Speaker == "operator" && Contains(t.Text, "転送は不要", "転送の必要はな")))
                {
                    reasons.Add("不要転送");
                }
            }

            var urgent = reasons.Any(r => r is "回答訂正" or "回答矛盾") &&
                (insight?.Severe == true || context.Any(t => Contains(t.Text, "重大な誤案内", "誤請求", "情報漏洩", "損害", "不正送金", "命に関わる")));
            var evidence = new ProposalEvidence(
                call.Id,
                publication.Id,
                [.. queries.SelectMany(q => q.Candidates).Distinct()],
                [.. queries.SelectMany(q => q.Used).Distinct()],
                at,
                string.Join("・", reasons));
            facts.Add(new(topic, evidence, [.. reasons], urgent));
        }

        return facts.Count == 0 ? null : new(call.Id, expires, department, language, [.. facts]);
    }

    private static bool Contains(string text, params string[] terms) =>
        terms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static string Language(string? language, string first) => language switch
    {
        "ja" or "ja-JP" or "日本語" => "日本語",
        "en" or "en-US" or "英語" or "English" => "英語",
        "zh" or "zh-CN" or "中国語" or "中文" => "中国語",
        "ko" or "ko-KR" or "韓国語" or "한국어" => "韓国語",
        _ when first.Any(c => c is >= '가' and <= '힣') => "韓国語",
        _ when first.Any(c => c is >= 'ぁ' and <= 'ヿ') => "日本語",
        _ when first.Any(c => c is >= '一' and <= '龥') => "中国語",
        _ when first.Any(char.IsAsciiLetter) => "英語",
        _ => "日本語",
    };
}
