import { History } from "lucide-react";
import type { CallRecord } from "./api/@types";
import { statuses } from "./call-status";
import "./call-timeline.css";

type EventKind = "call" | "ai" | "transfer" | "answer" | "issue";
type Entry = {
  key: string;
  at: number;
  kind: EventKind;
  title: string;
  detail?: string;
};

const clock = new Intl.DateTimeFormat("ja-JP", {
  hour: "2-digit",
  minute: "2-digit",
  second: "2-digit",
  hourCycle: "h23",
});

function duration(ms: number) {
  const seconds = Math.floor(ms / 1000);
  const pad = (value: number) => String(value).padStart(2, "0");
  return (
    (seconds >= 3600 ? pad(Math.floor(seconds / 3600)) + ":" : "") +
    pad(Math.floor(seconds / 60) % 60) +
    ":" +
    pad(seconds % 60)
  );
}

function entries(call: CallRecord) {
  const events: Entry[] = [];
  function add(
    key: string,
    time: string | null | undefined,
    kind: EventKind,
    title: string,
    detail?: string,
  ) {
    if (!time) return;
    const at = Date.parse(time);
    if (Number.isFinite(at)) events.push({ key, at, kind, title, detail });
  }
  add(
    "start",
    call.started,
    "call",
    call.id.startsWith("console-") ? "テスト開始" : "着信",
  );
  const sessions = (call.aiSessions ?? [])
    .filter((s) => Number.isFinite(Date.parse(s.started)))
    .sort((a, b) => Date.parse(a.started) - Date.parse(b.started));
  for (const [index, session] of sessions.entries()) {
    add(
      "ai-" + session.id,
      session.started,
      "ai",
      index ? "AI 再接続" : "AI 接続",
    );
    add("close-" + session.id, session.ended, "ai", "AI 接続終了");
  }
  for (const t of call.transfers ?? []) {
    const department =
      t.name +
      (t.webIdentity || t.operatorId
        ? "（ブラウザー）"
        : t.number
          ? "（外線）"
          : "");
    const action =
      t.delegation === "manual"
        ? "ライブ監視から介入"
        : t.delegation === "fallback"
          ? "AI 応対障害による転送"
          : "転送開始";
    add("transfer-" + t.id, t.started, "transfer", action, department);
    const start = Date.parse(t.started);
    const end = Date.parse(t.ended ?? "");
    const answer = Date.parse(t.answered ?? "");
    // 結果通知で応答を補った履歴は応答と終了が同時刻。待ち時間を推定しない。
    const known =
      Number.isFinite(answer) &&
      (!Number.isFinite(end) || answer < end) &&
      (!Number.isFinite(start) || answer >= start);
    if (known) {
      const wait = Number.isFinite(start)
        ? " · 応答待ち " + duration(answer - start)
        : "";
      add(
        "answer-" + t.id,
        t.answered,
        "answer",
        "担当者応答",
        department + wait,
      );
    }
    const result = statuses[t.result] ?? t.result;
    const elapsed =
      known && Number.isFinite(end)
        ? " · 通話 " + duration(end - answer)
        : end >= start
          ? " · 結果まで " + duration(end - start)
          : "";
    add(
      "result-" + t.id,
      t.ended,
      t.result === "completed" ? "answer" : "transfer",
      "転送結果 · " + result,
      department + elapsed,
    );
    add("resume-" + t.id, t.ntt?.resumed, "ai", "AI 復帰案内", t.name);
  }
  const issues = new Set<string>();
  for (const item of call.disconnects ?? []) {
    const key = JSON.stringify([
      item.segment,
      item.at,
      item.connection,
      item.reason,
    ]);
    if (issues.has(key)) continue;
    issues.add(key);
    add(
      key,
      item.at,
      "issue",
      "接続・保存の問題",
      item.connection + " · " + item.reason,
    );
  }
  const status = call.status;
  add(
    "end",
    call.ended,
    "call",
    "終話",
    status ? (statuses[status] ?? status) : undefined,
  );
  return events.sort((a, b) => a.at - b.at);
}

export function CallTimeline({
  call,
  live = false,
}: {
  call: CallRecord;
  live?: boolean;
}) {
  const start = Date.parse(call.started);
  const end = Date.parse(call.ended ?? "");
  const timeline = entries(call);
  const list =
    timeline.length === 0 ? (
      <p className="message">表示できる時刻がありません。</p>
    ) : (
      <ol className="call-timeline" aria-label="通話イベント">
        {timeline.map(({ key, at, title, kind, detail }) => (
          <li key={key} data-kind={kind}>
            <time
              dateTime={new Date(at).toISOString()}
              title={new Date(at).toLocaleString("ja-JP")}
            >
              {clock.format(at)}
              {at >= start && (
                <small aria-label={"経過時間 " + duration(at - start)}>
                  +{duration(at - start)}
                </small>
              )}
            </time>
            <div>
              <strong>{title}</strong>
              {detail && <p>{detail}</p>}
            </div>
          </li>
        ))}
      </ol>
    );
  if (live)
    return (
      <details className="live-timeline">
        <summary>通話タイムライン</summary>
        {list}
      </details>
    );
  return (
    <section className="panel section">
      <div className="section-head">
        <h2>
          <History size={20} aria-hidden="true" />
          通話タイムライン
        </h2>
        {end >= start && (
          <span className="subtle">通話時間 {duration(end - start)}</span>
        )}
      </div>
      {list}
    </section>
  );
}
