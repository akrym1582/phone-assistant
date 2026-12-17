import { useState } from "react";
import useSWR from "swr";
import axios from "axios";
import type { DraftSource } from "./knowledge-source";
import { Button } from "./components/ui/button";

type Insight = {
  id: string;
  started: string;
  updated: string;
  live: boolean;
  severe: boolean;
  summary: string;
  emotion: string;
  emotionReason?: string;
  risk: string;
  reason: string;
  urgency: string;
  language: string;
  translation: string;
  resolution: string;
  category: string;
  quality: {
    speaker: string;
    score: number;
    feedback: string;
    points: (number | null)[];
  }[];
  gaps: string[];
  suggestion: string;
  references: { id: string; question: string; answer: string }[];
  tasks: { title: string; quote: string; due: string | null }[];
};

const sections = ["挨拶", "配慮", "用件", "確認", "正確性", "ルール", "終話"];
const fetchPage = async (url: string) => (await axios.get<Insight[]>(url)).data;

export function groupGaps(rows: Pick<Insight, "gaps" | "id">[]) {
  const groups: { question: string; ids: Set<string>; words: Set<string> }[] =
    [];
  for (const row of rows) {
    for (const question of row.gaps) {
      const s = question
        .normalize("NFKC")
        .toLowerCase()
        .replace(/[\p{P}\s]/gu, "");
      if (!s) continue;
      const words = new Set(
        Array.from({ length: Math.max(s.length - 1, 1) }, (_, i) =>
          s.slice(i, i + 2),
        ),
      );
      const match = groups.find((g) => {
        const overlap = [...words].filter((x) => g.words.has(x)).length;
        return (overlap * 2) / (words.size + g.words.size) >= 0.72;
      });
      if (match) match.ids.add(row.id);
      else groups.push({ question, ids: new Set([row.id]), words });
    }
  }
  return groups.sort((a, b) => b.ids.size - a.ids.size);
}

function Details({ row }: { row: Insight }) {
  return (
    <section className="panel message stack">
      <strong>
        {[row.category, row.resolution, row.language, row.urgency]
          .filter(Boolean)
          .join(" ・ ")}
      </strong>
      {row.summary && <p>{row.summary}</p>}
      {row.severe && (
        <strong role="alert" className="text-red-700">
          危険語を検出。発言を確認してください
        </strong>
      )}
      {row.reason && (
        <p className={row.risk === "高" ? "text-red-700" : ""}>
          リスク {row.risk} {row.reason}
        </p>
      )}
      {row.emotion && (
        <p>
          感情の推定 {row.emotion}
          {row.emotionReason && `（${row.emotionReason}）`}
        </p>
      )}
      {row.suggestion && (
        <p className="whitespace-pre-line">担当者向け提案 {row.suggestion}</p>
      )}
      {row.references.map((x) => (
        <details key={x.id}>
          <summary>関連資料 {x.question}</summary>
          <p>{x.answer}</p>
        </details>
      ))}
      {row.tasks.map((x) => (
        <p key={x.quote}>
          <strong>{x.title}</strong> {x.due && new Date(x.due).toLocaleString()}
          「{x.quote}」
        </p>
      ))}
      {row.quality.map((q) => (
        <details key={q.speaker}>
          <summary>
            {q.speaker === "assistant" ? "AI" : "担当者"}応対 {q.score} / 100
          </summary>
          <p>
            {q.points
              .map((p, i) => sections[i] + " " + (p ?? "対象外"))
              .join(" ・ ")}
          </p>
          <p>{q.feedback}</p>
        </details>
      ))}
      {row.translation && (
        <details>
          <summary>日本語訳</summary>
          <p className="whitespace-pre-line">{row.translation}</p>
        </details>
      )}
      <small className="subtle">
        AIによる参考情報 {new Date(row.updated).toLocaleString()}
      </small>
    </section>
  );
}

export function LiveInsights({
  id,
  canEdit,
}: {
  id: string;
  canEdit?: boolean;
}) {
  const [message, setMessage] = useState("");
  const url = "/api/insights/" + encodeURIComponent(id);
  const { data } = useSWR(
    id && !id.startsWith("console-") ? url : null,
    async (key: string) => (await axios.get<Insight>(key)).data,
    { refreshInterval: canEdit ? 10000 : 5000 },
  );
  async function request() {
    try {
      await axios.post(
        url + "/review",
        {},
        { headers: { "X-Phone-Admin": "1" } },
      );
      setMessage("再分析を受け付けました。更新日時をご確認ください。");
    } catch {
      setMessage("分析設定、発信者の発話、通話終了を確認してください。");
    }
  }
  return (
    <>
      {data && <Details row={data} />}
      {canEdit && (
        <div className="message">
          <Button
            type="button"
            variant="outline"
            onClick={() => void request()}
          >
            AI 再分析
          </Button>
          <span role="status">{message}</span>
        </div>
      )}
    </>
  );
}

function distribution(values: string[]) {
  const counts = new Map<string, number>();
  for (const value of values.filter(Boolean))
    counts.set(value, (counts.get(value) ?? 0) + 1);
  return [...counts].map(([key, n]) => key + " " + n + "件").join(" ・ ");
}

export function Insights({
  page,
  create,
}: {
  page: string;
  create?: (draft: DraftSource) => void;
}) {
  const [pages, setPages] = useState<string[]>([""]);
  const before = pages.at(-1);
  const { data, error } = useSWR(
    "/api/insights?before=" + encodeURIComponent(before ?? ""),
    fetchPage,
    { refreshInterval: 30000 },
  );
  const rows = data ?? [];
  const gaps = groupGaps(rows);
  const scores = rows.flatMap((row) => row.quality.map((q) => q.score));
  const average = scores.length
    ? Math.round(scores.reduce((a, b) => a + b, 0) / scores.length) + "点"
    : "未採点";
  const risks = rows.filter((row) => row.severe || row.risk === "高");
  if (page === "summary" && !rows.length) return null;
  if (error) return <p role="alert">分析結果を読み込めませんでした。</p>;
  if (!data) return <p>集計中…</p>;
  return (
    <div className="stack">
      <section className="panel message stack">
        <strong>分析対象 {rows.length} 件（通話 ID 順、ページ単位）</strong>
        <div className="flex flex-wrap gap-6">
          <a href="#quality">平均品質 {average}</a>
          <a href="#risk">高リスク・危険語 {risks.length}件</a>
          <a href="#faq">未回答の質問 {gaps.length}種類</a>
        </div>
        {(["category", "emotion", "language"] as const).map((k) => (
          <p className="subtle" key={k}>
            {distribution(rows.map((r) => r[k]))}
          </p>
        ))}
      </section>
      {page === "faq"
        ? gaps.map((g) => (
            <section className="panel message stack" key={g.question}>
              <strong>
                {g.question} {g.ids.size}件
              </strong>
              {[...g.ids].map((id) => (
                <a key={id} href={"#history/" + id}>
                  受電履歴を開く {id}
                </a>
              ))}
              {create && (
                <Button
                  type="button"
                  onClick={() => create({ question: g.question, answer: "" })}
                >
                  下書きに取り込む
                </Button>
              )}
            </section>
          ))
        : page !== "summary" &&
          [...rows]
            .sort((a, b) =>
              page === "risk"
                ? Number(risks.includes(b)) - Number(risks.includes(a))
                : Date.parse(b.started) - Date.parse(a.started),
            )
            .map((row) => (
              <div key={row.id}>
                <a href={row.live ? "#live" : "#history/" + row.id}>
                  {new Date(row.started).toLocaleString()}
                  {row.live ? "監視へ" : "受電履歴へ"}
                </a>
                <Details row={row} />
              </div>
            ))}
      {page !== "summary" && (
        <div className="flex gap-2">
          <Button
            variant="outline"
            disabled={pages.length === 1}
            onClick={() => setPages(pages.slice(0, -1))}
          >
            前へ
          </Button>
          <Button
            variant="outline"
            disabled={rows.length < 50}
            onClick={() => setPages([...pages, rows[rows.length - 1].id])}
          >
            次へ
          </Button>
        </div>
      )}
    </div>
  );
}
