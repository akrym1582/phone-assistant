import {
  ArrowRight,
  Lightbulb,
  MessageCircle,
  ShieldAlert,
  Sparkles,
} from "lucide-react";
import type { CallInsights, CallRecord } from "./api/@types";

export function liveRisk(call: CallRecord, row?: CallInsights) {
  return call.assessment?.risk === "高"
    ? "高"
    : row?.risk || call.assessment?.risk;
}

function Badge({ risk }: { risk: string }) {
  return (
    <span className="risk" data-risk={risk}>
      {["高", "中", "低"].includes(risk) ? risk + "リスク" : risk}
    </span>
  );
}

type Props = { call: CallRecord; row?: CallInsights; features: string[] };

export function CallSignals({ call, row, features }: Props) {
  const risk = features.includes("risk") && liveRisk(call, row);
  const emotion = features.includes("emotion") && row?.emotion;
  return (
    <>
      <span className="call-signals">
        {risk && <Badge risk={risk} />}
        {features.includes("risk") && row?.severe && (
          <span className="signal-warning">危険語</span>
        )}
        {emotion && (
          <span className="tone">
            <MessageCircle size={13} />
            {emotion}
          </span>
        )}
        {!risk && !emotion && !row && (
          <span className="subtle">
            {call.transcripts?.some((t) => t.speaker === "caller")
              ? "分析待ち"
              : "発話待ち"}
          </span>
        )}
      </span>
      {row?.summary && <span className="call-topic">{row.summary}</span>}
    </>
  );
}

export function LiveAnalysis({
  call,
  row,
  features,
  failed,
}: Props & { failed: boolean }) {
  const risk = features.includes("risk");
  const emotion = features.includes("emotion");
  const assist = features.includes("assist");
  const languages = features.includes("languages");
  const level = liveRisk(call, row);
  const reason =
    call.assessment?.risk === "高" ? call.assessment.reason : row?.reason;
  return (
    <section className="live-analysis" aria-label="通話中の分析">
      <div className="analysis-title">
        <strong>
          <Sparkles size={16} />
          通話中の分析
        </strong>
        <small>
          {failed
            ? "更新できません"
            : row
              ? "AI 推定・参考情報"
              : call.transcripts?.some((t) => t.speaker === "caller")
                ? "分析待ち"
                : "発信者の発話待ち"}
          {row && (
            <time>
              {" "}
              {new Date(row.updated).toLocaleTimeString("ja-JP")} 更新
            </time>
          )}
        </small>
      </div>
      {row && (
        <div className="analysis-subject">
          {row.summary && <strong>{row.summary}</strong>}
          <span>
            {[
              row.category,
              row.urgency && "緊急度 " + row.urgency,
              languages && row.language,
            ]
              .filter(Boolean)
              .join("　·　")}
          </span>
        </div>
      )}
      {(risk || emotion) && (
        <div className="analysis-cards">
          {risk && (
            <div className="analysis-cell" data-risk={level}>
              <div>
                <ShieldAlert size={16} />
                リスク{level && <Badge risk={level} />}
              </div>
              {row?.severe && (
                <strong className="signal-warning">
                  危険語を検出。原文を確認してください。
                </strong>
              )}
              <p>
                {reason ||
                  (level ? "判定理由なし" : "判定に必要な発話を待っています。")}
              </p>
            </div>
          )}
          {emotion && (
            <div className="analysis-cell">
              <div>
                <MessageCircle size={16} />
                発信者の感情
                {row?.previousEmotion && (
                  <>
                    <span className="subtle">{row.previousEmotion}</span>
                    <ArrowRight size={14} />
                  </>
                )}
                {row?.emotion && <span className="tone">{row.emotion}</span>}
              </div>
              <p>
                {row?.emotionReason ||
                  (row?.emotion
                    ? "発言内容からの推定です。"
                    : "まだ推定できません。")}
              </p>
            </div>
          )}
        </div>
      )}
      {assist && row?.suggestion && (
        <p className="analysis-advice">
          <Lightbulb size={16} />
          <strong>次の対応案</strong>
          {row.suggestion}
        </p>
      )}
      {assist &&
        row?.references?.map((ref) => (
          <details key={ref.id}>
            <summary>関連資料 {ref.question}</summary>
            {ref.answer}
          </details>
        ))}
      {languages && row?.translation && (
        <details>
          <summary>日本語訳</summary>
          <p className="whitespace-pre-line">{row.translation}</p>
        </details>
      )}
    </section>
  );
}
