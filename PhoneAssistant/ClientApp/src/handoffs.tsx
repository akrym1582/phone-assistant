import axios from "axios";
import { useEffect, useState } from "react";
import type { HandoffBrief } from "./api/@types";
import "./handoffs.css";

export function Handoffs({ attempt }: { attempt?: string }) {
  const [briefs, setBriefs] = useState<HandoffBrief[]>([]);
  useEffect(() => {
    const request = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    async function refresh() {
      try {
        const response = await axios.get<HandoffBrief[]>(
          "/api/operator/handoffs",
          {
            params: { attempt },
            signal: request.signal,
            timeout: 3000,
          },
        );
        if (request.signal.aborted) return;
        if (response.status === 204) {
          setBriefs([]);
          return;
        }
        setBriefs(Array.isArray(response.data) ? response.data : []);
      } catch {
        if (request.signal.aborted) return;
        setBriefs([]);
      }
      timer = setTimeout(refresh, 2500);
    }
    void refresh();
    return () => {
      request.abort();
      clearTimeout(timer);
    };
  }, [attempt]);

  return briefs.map((brief) => (
    <section key={brief.attempt} className="handoff-card" aria-label="引き継ぎ">
      <header>
        <h3>引き継ぎ · {brief.department}</h3>
        <strong>本人確認は未実施</strong>
      </header>
      <p>{brief.purpose}</p>
      <small>
        転送理由 {brief.reason} ·{" "}
        {brief.analyzed ? "AI による発話の抜粋" : "直近の発話"}
      </small>
      <dl>
        <dt>システム確認済み</dt>
        <dd>{brief.department}に接続済み</dd>
        {(
          [
            ["聞き取り済み（自己申告）", brief.heard],
            ["案内済み", brief.guidance],
            ["直近の訂正", brief.corrections],
            ["要確認", brief.pending],
          ] as const
        ).map(
          ([label, positions]) =>
            positions.length > 0 && (
              <div key={label}>
                <dt>{label}</dt>
                <dd>
                  {positions.map((i) => (
                    <p key={i}>
                      {brief.sources[Number(i)].text}{" "}
                      <small>発話 {Number(i) + 1}</small>
                    </p>
                  ))}
                </dd>
              </div>
            ),
        )}
        <dt>次の確認</dt>
        <dd>所定の本人確認手順を実施してください。</dd>
        {brief.knowledge.length > 0 && (
          <>
            <dt>参照ナレッジ</dt>
            <dd>{brief.knowledge.join("、")}</dd>
          </>
        )}
      </dl>
      {brief.sources.length > 0 && (
        <details>
          <summary>転送前の発話を確認（{brief.sources.length}件）</summary>
          {brief.sources.map((line, i) => (
            <p key={line.segment + line.at + line.speaker}>
              <small>
                発話 {Number(i) + 1} ·{" "}
                {new Date(line.at).toLocaleTimeString("ja-JP")} ·{" "}
                {line.speaker === "caller"
                  ? "発信者"
                  : line.speaker === "operator"
                    ? "担当者"
                    : "AI"}
              </small>{" "}
              {line.text}
            </p>
          ))}
        </details>
      )}
    </section>
  ));
}
