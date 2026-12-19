import { useState, useSyncExternalStore, type FormEvent } from "react";
import axios from "axios";
import useSWR from "swr";
import { Button } from "./components/ui/button";
import "./cases.css";

type Update = {
  at: string;
  actor: string;
  status: string;
  owner: string;
  note: string;
  department: string;
  priority: string;
  due: string | null;
};
type Ticket = Omit<Update, "actor" | "at" | "note"> & {
  id: string;
  callId: string;
  key: string;
  title: string;
  phone: string | null;
  version: number;
  history: Update[];
};
type Customer = {
  id: string;
  version: number;
  company: string;
  name: string;
  department: string;
  phones: string[];
  note: string;
};
type Caller = {
  data: {
    department: string;
    phone: string | null;
    matches: Customer[];
    count: number;
    open: Ticket[];
    candidate?: string;
  };
  departments: string[] | null;
  manual: boolean;
  register: boolean;
};
type Page<T> = {
  items: T[];
  next?: string;
  enabled: boolean;
  departments: string[] | null;
  edit: boolean;
};
const http = axios.create({ headers: { "X-Phone-Admin": "1" } });
const read = async <T,>(url: string): Promise<T> =>
  (await http.get<T>(url)).data;
const date = (value?: string | null) =>
  value ? new Date(value).toLocaleString("ja-JP") : "期限なし";
const local = (value?: string | null) =>
  value
    ? new Date(Date.parse(value) - new Date(value).getTimezoneOffset() * 60000)
        .toISOString()
        .slice(0, 16)
    : "";
const fresh = () => crypto.randomUUID().replaceAll("-", "");
const failure =
  "保存できません。入力内容や更新権限を確認し、競合した場合は再読み込みしてください。";
const finished = (t: Ticket) => ["対応済み", "対応不要"].includes(t.status);
const overdue = (t: Ticket) =>
  !finished(t) && !!t.due && Date.parse(t.due) < Date.now();
const criteria: Record<string, (t: Ticket) => boolean> = {
  全件: () => true,
  未対応: (t) => t.status === "未対応",
  対応中: (t) => t.status === "対応中",
  折り返し待ち: (t) => !finished(t) && t.key === "callback",
  期限超過: overdue,
  高リスク: (t) => !finished(t) && t.priority === "緊急",
  対応済み: finished,
};
function usePages<T>(base: string) {
  const [cursors, setCursors] = useState([""]);
  const { data, error, mutate } = useSWR(
    base +
      (base.includes("?") ? "&" : "?") +
      "before=" +
      encodeURIComponent(cursors.at(-1)!),
    read<Page<T>>,
    { refreshInterval: 30000 },
  );
  const next = data?.next;
  const buttons = (
    <div className="cc-actions">
      <Button
        disabled={cursors.length === 1}
        onClick={() => setCursors(cursors.slice(0, -1))}
      >
        前へ
      </Button>
      <Button
        disabled={!next}
        onClick={() => next && setCursors([...cursors, next])}
      >
        次へ
      </Button>
    </div>
  );
  return {
    data,
    mutate,
    buttons,
    empty: error ? (
      <p role="alert">読み込みに失敗しました</p>
    ) : (
      <p>{data ? "設定で有効にしてください" : "読み込み中…"}</p>
    ),
  };
}

function CaseForm({
  item,
  callId,
  departments,
  department,
  done,
}: {
  item?: Ticket;
  callId: string;
  departments: string[] | null;
  department: string;
  done: () => void;
}) {
  const [id] = useState(fresh);
  const [message, setMessage] = useState("");
  const [busy, setBusy] = useState(false);
  async function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const values = Object.fromEntries(new FormData(e.currentTarget));
    setBusy(true);
    try {
      await http.put("/api/cases", {
        ...values,
        id: item?.id ?? id,
        callId,
        version: item?.version ?? 0,
        due: values.due ? new Date(String(values.due)).toISOString() : null,
      });
      setMessage("保存しました");
      done();
    } catch {
      setMessage(failure);
    } finally {
      setBusy(false);
    }
  }
  return (
    <form className="cc-grid" onSubmit={submit}>
      <label>
        用件
        <input
          name="title"
          required
          maxLength={1000}
          defaultValue={item?.title}
        />
      </label>
      <label>
        担当部署 ID
        {departments === null ? (
          <input name="department" defaultValue={department} />
        ) : (
          <select name="department" defaultValue={department}>
            {departments.map((d) => (
              <option key={d}>{d}</option>
            ))}
          </select>
        )}
      </label>
      <label>
        担当者
        <input name="owner" defaultValue={item?.owner} />
      </label>
      <label>
        状態
        <select name="status" defaultValue={item?.status}>
          {["未対応", "対応中", "対応済み", "対応不要"].map((s) => (
            <option key={s}>{s}</option>
          ))}
        </select>
      </label>
      <label>
        優先度
        <select name="priority" defaultValue={item?.priority ?? "通常"}>
          {["緊急", "高", "通常"].map((s) => (
            <option key={s}>{s}</option>
          ))}
        </select>
      </label>
      <label>
        期限
        <input
          type="datetime-local"
          name="due"
          defaultValue={local(item?.due)}
        />
      </label>
      <label>
        対応メモ（完了時は必須）
        <textarea name="note" maxLength={2000} />
      </label>
      <Button type="submit" disabled={busy}>
        案件を保存
      </Button>
      <span role="status">{message}</span>
    </form>
  );
}

function subscribe(update: () => void) {
  window.addEventListener("hashchange", update);
  return () => window.removeEventListener("hashchange", update);
}
export function Cases() {
  const hash = useSyncExternalStore(subscribe, () => location.hash);
  const token = hash.split("/")[1] ?? "";
  const suffix =
    Object.keys(criteria).find((key) => encodeURIComponent(key) === token) ??
    token;
  return <CasePage key={suffix} suffix={suffix} />;
}
function CasePage({ suffix }: { suffix: string }) {
  const id = /^[a-fA-F0-9]{32,64}$/.test(suffix) ? suffix : "";
  const [filter, setFilter] = useState(
    Object.hasOwn(criteria, suffix) ? suffix : "全件",
  );
  const { data, buttons, mutate, empty } = usePages<Ticket>(
    "/api/cases?id=" + id,
  );
  if (!data?.enabled) return empty;
  return (
    <section className="cc">
      <div className="cc-actions">
        <label>
          ページ内の状態{" "}
          <select value={filter} onChange={(e) => setFilter(e.target.value)}>
            {Object.keys(criteria).map((k) => (
              <option key={k}>{k}</option>
            ))}
          </select>
        </label>
        {id ? <a href="#cases">すべての案件</a> : buttons}
      </div>
      {data.items.filter(criteria[filter]).map((t) => (
        <details key={t.id} open={!!id}>
          <summary>
            <strong>
              {t.status} · {t.priority}
            </strong>
            {t.title} {t.phone} {t.owner || "担当未定"}
            <span className={overdue(t) ? "cc-alert" : ""}>
              {overdue(t) && "期限超過 "}
              {date(t.due)}
            </span>
          </summary>
          <a href={"#history/" + t.callId}>受電履歴</a>
          {t.history.map((h) => (
            <p key={h.at}>
              {date(h.at)} {h.actor} {h.department} {h.owner} {h.status} ·{" "}
              {h.priority} {date(h.due)} {h.note}
            </p>
          ))}
          {(!data.departments || data.departments.includes(t.department)) && (
            <CaseForm
              key={t.version}
              item={t}
              callId={t.callId}
              departments={data.departments}
              department={t.department}
              done={() => void mutate()}
            />
          )}
        </details>
      ))}
      {!data.items.some(criteria[filter]) && (
        <p>このページに該当する案件はありません。</p>
      )}
    </section>
  );
}

export function CaseSummary() {
  const { data } = useSWR("/api/cases/summary", read<Record<string, number>>, {
    refreshInterval: 30000,
  });
  return data && Object.keys(data).length ? (
    <section className="cc cc-actions panel message">
      {Object.entries(data).map(([k, v]) => (
        <a href={"#cases/" + encodeURIComponent(k)} key={k}>
          {k} <strong>{v}</strong>
        </a>
      ))}
    </section>
  ) : null;
}

function CustomerForm({
  item,
  phone,
  candidate,
  done,
}: {
  item?: Customer;
  phone?: string;
  candidate?: string;
  done: () => void;
}) {
  const [id] = useState(fresh);
  const [msg, setMsg] = useState("");
  const [busy, setBusy] = useState(false);
  async function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const values = Object.fromEntries(new FormData(e.currentTarget));
    setBusy(true);
    try {
      await http.put("/api/customers", {
        ...values,
        id: item?.id ?? id,
        version: item?.version ?? 0,
        phones: String(values.phones)
          .trim()
          .split(/[,、\n]+/)
          .map((s) => s.trim()),
      });
      setMsg("登録しました");
      done();
    } catch {
      setMsg(failure);
    } finally {
      setBusy(false);
    }
  }
  return (
    <form className="cc-grid" onSubmit={submit}>
      <label>
        会社名
        <input name="company" defaultValue={item?.company} />
      </label>
      <label>
        氏名
        <input name="name" defaultValue={item?.name ?? candidate} />
      </label>
      <label>
        部署
        <input name="department" defaultValue={item?.department} />
      </label>
      <label>
        電話番号（複数は改行）
        <textarea
          name="phones"
          required
          defaultValue={item?.phones.join("\n") ?? phone}
        />
      </label>
      <label>
        メモ
        <textarea name="note" maxLength={2000} defaultValue={item?.note} />
      </label>
      <Button type="submit" disabled={busy}>
        顧客を保存
      </Button>
      {item && (
        <Button
          variant="outline"
          type="button"
          disabled={busy}
          onClick={async () => {
            if (confirm("この顧客を削除しますか？")) {
              try {
                await http.delete("/api/customers/" + item.id);
                done();
              } catch {
                setMsg(failure);
              }
            }
          }}
        >
          顧客を削除
        </Button>
      )}
      <span role="status">{msg}</span>
    </form>
  );
}

function Previous({ number }: { number: string }) {
  const { data } = useSWR(
    "/api/calls?customerNumber=" + encodeURIComponent(number),
    read<{ items: { id: string; started: string }[] }>,
  );
  return (
    <p>
      {number}{" "}
      {data?.items.map((c) => (
        <a key={c.id} href={"#history/" + c.id}>
          {date(c.started)}{" "}
        </a>
      ))}
    </p>
  );
}
export function Customers() {
  const { data, buttons, mutate, empty } = usePages<Customer>("/api/customers");
  const [add, setAdd] = useState(false);
  const [q, setQ] = useState("");
  const [expanded, setExpanded] = useState("");
  if (!data?.enabled) return empty;
  return (
    <section className="cc">
      <div className="cc-actions">
        <input
          aria-label="ページ内検索"
          placeholder="ページ内検索"
          value={q}
          onChange={(e) => setQ(e.target.value)}
        />
        {data.edit && <Button onClick={() => setAdd(!add)}>顧客を追加</Button>}
        {buttons}
      </div>
      {add && (
        <CustomerForm
          done={() => {
            setAdd(false);
            void mutate();
          }}
        />
      )}
      {data.items
        .filter((c) =>
          [c.company, c.name, ...c.phones].some((v) => v.includes(q)),
        )
        .map((c) => (
          <details
            key={c.id}
            open={expanded === c.id}
            onToggle={(e) => {
              if (e.currentTarget.open) setExpanded(c.id);
              else if (expanded === c.id) setExpanded("");
            }}
          >
            <summary>
              {c.company} {c.name} {c.department} {c.phones.join(" / ")}
            </summary>
            <p>{c.note}</p>
            <h3>過去の受電</h3>
            {expanded === c.id &&
              c.phones.map((n) => <Previous number={n} key={n} />)}
            {data.edit && (
              <CustomerForm
                key={c.version}
                item={c}
                done={() => void mutate()}
              />
            )}
          </details>
        ))}
    </section>
  );
}

export function CallerInfo({ id }: { id: string }) {
  const { data, mutate } = useSWR(
    id && !id.startsWith("console-")
      ? "/api/cases/caller/" + encodeURIComponent(id)
      : null,
    read<Caller>,
  );
  const [saved, setSaved] = useState("");
  if (!data) return null;
  const { count, phone, matches, candidate, open, department } = data.data;
  return (
    <section className="cc" key={id}>
      {count >= 2 && (
        <strong className={count >= 3 ? "cc-alert" : ""}>
          {count >= 3 ? "注意 · " : ""}再入電 {count}回
        </strong>
      )}
      {matches.length > 0 && (
        <p>
          顧客候補（本人確認が必要）{" "}
          {matches.map((c) => c.company + " " + c.name).join(" / ")}
        </p>
      )}
      {open.map((t) => (
        <p key={t.id}>
          <a
            className={t.priority === "緊急" ? "cc-alert" : ""}
            href={"#cases/" + t.id}
          >
            未解決 · {t.priority} {t.title}
          </a>
        </p>
      ))}
      {data.register && phone && !matches.length && (
        <details>
          <summary>顧客登録候補を確認 {candidate}</summary>
          <CustomerForm
            phone={phone}
            candidate={candidate === "不明" ? "" : candidate}
            done={() => void mutate()}
          />
        </details>
      )}
      {data.manual && (!data.departments || data.departments.length > 0) && (
        <details>
          <summary>案件作成</summary>
          {saved === id ? (
            <p>
              保存しました。
              <button type="button" onClick={() => setSaved("")}>
                別の案件を作成
              </button>
            </p>
          ) : (
            <CaseForm
              callId={id}
              department={department}
              departments={data.departments}
              done={() => {
                setSaved(id);
                void mutate();
              }}
            />
          )}
        </details>
      )}
    </section>
  );
}
