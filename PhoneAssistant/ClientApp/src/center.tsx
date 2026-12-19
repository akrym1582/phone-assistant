import { useState } from "react";
import useSWR from "swr";
import axios from "axios";
import type { CenterSettings, PublishedSettings } from "./api/@types";
import { Button } from "./components/ui/button";

const groups = [
  [
    "業務管理",
    {
      cases: "対応案件",
      callback: "折り返しを登録",
      promises: "約束事項を登録",
      customers: "顧客管理",
      repeat: "再入電を検知",
      notifications: "画面内通知",
      escalation: "メールでエスカレーション",
    },
  ],
  [
    "通話制御",
    {
      takeover: "担当者による手動介入",
      nttTakeover: "NTT CPaaS でも手動介入を許可",
      fallback: "AI 障害時の代替応答",
      assist: "オペレーター支援",
    },
  ],
  [
    "分析と言語",
    {
      risk: "リアルタイムリスク検知",
      quality: "応対品質の採点",
      emotion: "感情傾向の分析（通話中・終話後）",
      faq: "未回答の質問を集計",
      languages: "多言語応対",
    },
  ],
] as const;
const http = axios.create({ headers: { "X-Phone-Admin": "1" } });
export function useCenter(enabled = true) {
  return useSWR(
    enabled ? "/api/center" : null,
    async (path) => (await http.get<CenterSettings>(path)).data,
    { refreshInterval: 60000 },
  );
}
export function Center() {
  const { data, error, mutate } = useCenter();
  const published = useSWR(
    "/api/settings",
    async (path) => (await http.get<PublishedSettings>(path)).data,
  );
  const [draft, setDraft] = useState<CenterSettings>();
  const [message, setMessage] = useState("");
  const [busy, setBusy] = useState(false);
  const value = draft ?? data;
  if (!value || !published.data)
    return (
      <p>
        {error || published.error
          ? "設定を取得できませんでした。"
          : "読み込み中…"}
      </p>
    );
  const departments = published.data.settings.departments;
  function update(change: Partial<CenterSettings>) {
    if (value) setDraft({ ...value, ...change });
    setMessage("");
  }
  function toggle(field: "features" | "languages", key: string, label: string) {
    if (!value) return;
    const all = value[field];
    return (
      <label key={key} className="inline">
        <input
          type="checkbox"
          checked={all.includes(key)}
          onChange={(e) =>
            update({
              [field]: e.target.checked
                ? [...all, key]
                : all.filter((x) => x !== key),
            })
          }
        />
        {label}
      </label>
    );
  }
  return (
    <form
      className="stack center-settings"
      onSubmit={async (e) => {
        e.preventDefault();
        setBusy(true);
        try {
          const departmentEmails = Object.fromEntries(
            departments
              .map((d) => [d.id, value.departmentEmails?.[d.id]?.trim() ?? ""])
              .filter(([, v]) => v),
          );
          const saved = await http.put<CenterSettings>("/api/center", {
            ...value,
            departmentEmails,
          });
          await mutate(saved.data, false);
          setDraft(undefined);
          setMessage("保存しました。");
        } catch (e) {
          setMessage(
            axios.isAxiosError(e) && e.response?.status === 409
              ? "別の編集者が更新しました。再読み込みしてください。"
              : "保存できません。部署・通知先・機能の組み合わせを確認してください。",
          );
        } finally {
          setBusy(false);
        }
      }}
    >
      <section className="panel section message stack">
        <h2>利用する機能</h2>
        <p className="subtle">
          折り返し・約束事項・エスカレーションには対応案件が必要です。手動介入は自動転送を禁止した通話にも適用されます。NTT
          回線は実機検証後に有効化してください。
        </p>
        {groups.map(([name, options]) => (
          <fieldset key={name}>
            <legend>{name}</legend>
            <div className="center-grid">
              {Object.entries(options).map(([key, label]) =>
                toggle("features", key, label),
              )}
            </div>
          </fieldset>
        ))}
      </section>
      <section className="panel section message stack">
        <h2>共通受付と通知先</h2>
        <div className="center-grid">
          <label>
            共通受付部署
            <select
              value={value.department}
              onChange={(e) => update({ department: e.target.value })}
            >
              <option value="">未割当</option>
              {departments.map((d) => (
                <option key={d.id} value={d.id}>
                  {d.name}
                </option>
              ))}
            </select>
          </label>
          <label>
            管理者メール
            <input
              type="email"
              value={value.supervisor}
              onChange={(e) => update({ supervisor: e.target.value })}
            />
          </label>
          {departments.map((d) => (
            <label key={d.id}>
              {d.name} の通知先
              <input
                type="email"
                value={value.departmentEmails?.[d.id] ?? ""}
                onChange={(e) =>
                  update({
                    departmentEmails: {
                      ...value.departmentEmails,
                      [d.id]: e.target.value,
                    },
                  })
                }
              />
            </label>
          ))}
          <label>
            未対応の通知まで（営業分）
            <input
              type="number"
              required
              min="1"
              max="10080"
              value={value.delayMinutes}
              onChange={(e) => update({ delayMinutes: e.target.value })}
            />
          </label>
          <label>
            再入電を確認する時間（時間）
            <input
              type="number"
              required
              min="1"
              max="720"
              value={value.repeatHours}
              onChange={(e) => update({ repeatHours: e.target.value })}
            />
          </label>
        </div>
      </section>
      <section className="panel section message stack">
        <h2>言語と評価</h2>
        <p>
          日本語を既定とし、多言語応対を有効にした場合に次の言語を追加します。
        </p>
        <div className="center-grid">
          {Object.entries({
            "en-US": "英語",
            "zh-CN": "中国語（簡体字）",
            "ko-KR": "韓国語",
          }).map(([key, label]) => toggle("languages", key, label))}
        </div>
        <label>
          応対評価の追加基準
          <textarea
            rows={4}
            maxLength={2000}
            value={value.rubric}
            onChange={(e) => update({ rubric: e.target.value })}
          />
        </label>
      </section>
      <div className="inline">
        <Button disabled={busy || !draft}>保存する</Button>
        <Button
          type="button"
          variant="outline"
          onClick={() => {
            setDraft(undefined);
            setMessage("");
            void mutate();
          }}
        >
          再読み込み
        </Button>
        <span role="status">{message}</span>
      </div>
    </form>
  );
}

type ActivityGroup = {
  count: number;
  calls: { id: string; number: string; started: string }[];
};
export function ActivitySummary({ repeat }: { repeat: boolean }) {
  const { data } = useSWR(
    "/api/center/activity",
    async (path) =>
      (
        await http.get<{
          hours: number;
          repeat: ActivityGroup;
          faults: ActivityGroup;
        }>(path)
      ).data,
    { refreshInterval: 60000 },
  );
  if (!data) return null;
  function list(label: string, group: ActivityGroup) {
    return (
      <details>
        <summary>
          {label} {group.count}件
        </summary>
        {group.calls.length === 0 ? (
          <p>対象なし</p>
        ) : (
          <ol>
            {group.calls.map((c) => (
              <li key={c.id}>
                <a href={"#history/" + c.id}>
                  {new Date(c.started).toLocaleString("ja-JP")} {c.number}
                </a>
              </li>
            ))}
          </ol>
        )}
      </details>
    );
  }
  return (
    <section className="panel section message stack">
      <h2>直近 {data.hours} 時間の着信</h2>
      <div className="center-grid">
        {repeat && list("再入電", data.repeat)}
        {list("AI 接続の中断", data.faults)}
      </div>
      <small>各一覧から最新20件の受電履歴を開けます。</small>
    </section>
  );
}
