import { useState } from "react";
import useSWR from "swr";
import type { DailyCalls } from "./api/@types";
import { Button } from "./components/ui/button";

export function Dashboard({ load }: { load: () => Promise<DailyCalls[]> }) {
  const [period, setPeriod] = useState(7);
  const { data, error, mutate, isValidating } = useSWR("dashboard", load, {
    refreshInterval: 60000,
  });
  if (error)
    return (
      <p role="alert">
        集計を取得できませんでした。
        <Button variant="outline" onClick={() => void mutate()}>
          再試行
        </Button>
      </p>
    );
  if (!data) return <p>集計中…</p>;
  const days = data.slice(-period);
  const sum = (key: Exclude<keyof DailyCalls, "date">) =>
    days.reduce((count, day) => count + Number(day[key] ?? 0), 0);
  const handled = sum("handled");
  const rate = (count: number) =>
    handled ? ((100 * count) / handled).toFixed(1) + "%" : "—";
  const seconds = handled ? Math.round(sum("seconds") / handled) : 0;
  const peak = Math.max(1, ...days.map((day) => Number(day.total ?? 0)));
  const cards = [
    ["着信数", sum("total") + " 件", "拒否・時間外を含む"],
    [
      "AI 完結率",
      rate(sum("completed")),
      sum("completed") + " 件が転送なしで正常終了",
    ],
    [
      "転送率",
      rate(sum("transferred")),
      sum("transferred") + " 件で転送を試行",
    ],
    [
      "平均通話時間",
      handled ? Math.floor(seconds / 60) + "分" + (seconds % 60) + "秒" : "—",
      "着信から終話まで",
    ],
    ["時間外・休業日", sum("closed") + " 件", "時間外・休業日の案内"],
    ["着信拒否", sum("blocked") + " 件", "番号制限による拒否"],
  ];
  return (
    <div className="stack">
      <div className="panel section-head flex-wrap">
        <div className="flex gap-2">
          {[1, 7, 30].map((n) => (
            <Button
              key={n}
              aria-pressed={period === n}
              variant={n === period ? "default" : "outline"}
              onClick={() => setPeriod(n)}
            >
              {n === 1 ? "今日" : n + "日間"}
            </Button>
          ))}
        </div>
        <Button
          variant="outline"
          disabled={isValidating}
          onClick={() => void mutate()}
        >
          更新
        </Button>
      </div>
      <div className="metrics">
        {cards.map(([label, value, detail]) => (
          <section className="panel metric" key={label}>
            <div>
              {label}
              <strong>{value}</strong>
              <span className="subtle">{detail}</span>
            </div>
          </section>
        ))}
      </div>
      <p className="subtle">
        保存中の履歴を集計。完結率・転送率・平均通話時間の対象は AI
        が応答して終了した {handled} 件です。
      </p>
      <section className="panel section">
        <div className="section-head">
          <h2>日別の着信</h2>
          <span className="subtle">
            {days[0]?.date} 〜 {days.at(-1)?.date}
          </span>
        </div>
        <div className="message stack">
          {days
            .slice()
            .reverse()
            .map((day) => (
              <div
                key={day.date}
                className="flex items-center gap-4 text-sm tabular-nums"
              >
                <time dateTime={day.date}>
                  {day.date.slice(5).replace("-", "/")}
                </time>
                <div className="flex-1 rounded bg-slate-100">
                  <div
                    className="h-3 rounded bg-teal-600"
                    style={{
                      width: (Number(day.total ?? 0) * 100) / peak + "%",
                    }}
                  />
                </div>
                <span className="min-w-14 text-right">{day.total ?? 0} 件</span>
              </div>
            ))}
        </div>
      </section>
    </div>
  );
}
