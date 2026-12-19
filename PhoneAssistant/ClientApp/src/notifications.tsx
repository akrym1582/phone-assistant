import axios from "axios";
import { Bell as BellIcon } from "lucide-react";
import { useState } from "react";
import useSWR, { useSWRConfig } from "swr";
import { Button } from "./components/ui/button";

const http = axios.create({ headers: { "X-Phone-Admin": "1" } });
const endpoint = "/api/notifications";
const status: Record<string, string> = {
  pending: "送信待ち",
  sending: "送信中",
  accepted: "送信受付済み",
  failed: "送信失敗",
  unknown: "送信結果不明",
};
type Page = {
  enabled: boolean;
  unread: number;
  more: boolean;
  items: {
    id: string;
    created: string;
    title: string;
    state: string;
    caseId?: string | null;
    callId: string;
    read: boolean;
  }[];
};

function useFeed(offset = 0) {
  return useSWR(
    offset ? endpoint + "?offset=" + offset : endpoint,
    async (key: string) => (await http.get<Page>(key)).data,
    { refreshInterval: 15000, shouldRetryOnError: false },
  );
}

export function Bell() {
  const { data } = useFeed();
  if (!data?.enabled) return null;
  return (
    <a
      className="ml-auto inline-flex items-center gap-2 rounded-full border border-slate-200 bg-white px-3 py-2 text-blue-800"
      href="#notifications"
      aria-label={`通知一覧 未読${data.unread}件`}
    >
      <BellIcon size={19} />
      {data.unread > 0 && (
        <span className="rounded-full bg-red-700 px-2 text-sm text-white">
          {data.unread}
        </span>
      )}
    </a>
  );
}

export function Notifications() {
  const [offset, setOffset] = useState(0);
  const [failed, setFailed] = useState(false);
  const { data, error, mutate } = useFeed(offset);
  const { mutate: refresh } = useSWRConfig();
  async function read(id: string) {
    setFailed(false);
    try {
      await http.post(endpoint + "/" + encodeURIComponent(id) + "/read");
      await mutate();
      if (offset) await refresh(endpoint);
    } catch {
      setFailed(true);
    }
  }
  if (error)
    return (
      <p role="alert">
        通知を取得できませんでした。
        <Button onClick={() => void mutate()}>再試行</Button>
      </p>
    );
  if (!data) return <p>通知を取得中…</p>;
  if (!data.enabled) return <p>管理画面内の通知は無効です。</p>;
  return (
    <section className="panel overflow-hidden">
      <div className="flex items-center justify-between border-b border-slate-200 p-4">
        <strong>未読 {data.unread}件</strong>
        <span className="text-sm text-slate-600">過去90日間</span>
      </div>
      {failed && (
        <p role="alert" className="p-4">
          既読にできませんでした。再度お試しください。
        </p>
      )}
      {!data.items.length && <p className="p-5">通知はありません。</p>}
      <ul>
        {data.items.map((n) => (
          <li
            key={n.id}
            className={
              "flex flex-wrap items-center justify-between gap-3 border-b border-slate-200 p-4 " +
              (n.read ? "" : "bg-blue-50")
            }
          >
            <div>
              <strong>{n.title}</strong>
              <div className="mt-1 text-sm text-slate-600">
                <time dateTime={n.created}>
                  {new Date(n.created).toLocaleString("ja-JP")}
                </time>{" "}
                {status[n.state]}
              </div>
            </div>
            <div className="flex items-center gap-3">
              {n.callId && (
                <a
                  className="text-blue-700 underline"
                  href={"#history/" + encodeURIComponent(n.callId)}
                >
                  受電履歴
                </a>
              )}
              {n.caseId && (
                <a
                  className="text-blue-700 underline"
                  href={"#cases/" + encodeURIComponent(n.caseId)}
                >
                  対応案件
                </a>
              )}
              {n.read ? (
                <span className="text-sm text-slate-600">既読</span>
              ) : (
                <Button variant="outline" onClick={() => void read(n.id)}>
                  既読にする
                </Button>
              )}
            </div>
          </li>
        ))}
      </ul>
      {(data.more || offset > 0) && (
        <div className="flex justify-end gap-3 p-4">
          <Button
            variant="outline"
            disabled={offset === 0}
            onClick={() => setOffset(offset - 50)}
          >
            前の50件
          </Button>
          <Button
            variant="outline"
            disabled={!data.more}
            onClick={() => setOffset(offset + 50)}
          >
            次の50件
          </Button>
        </div>
      )}
    </section>
  );
}
