import { statuses } from "./call-status";
import { CallTimeline } from "./call-timeline";
import { Fragment } from "react";
import { Center, useCenter, ActivitySummary } from "./center";
import { Cases, Customers, CallerInfo, CaseSummary } from "./cases";
import { Insights, LiveInsights } from "./insights";
import { Bell, Notifications } from "./notifications";
import { Takeover } from "./takeover";
import {
  ListChecks,
  Contact,
  BellRing,
  MessagesSquare,
  Gauge,
  TriangleAlert,
  SlidersHorizontal,
} from "lucide-react";
import { Audit } from "./audit";
import { KnowledgeSource, type DraftSource } from "./knowledge-source";
import { CallSignals, LiveAnalysis, liveRisk } from "./live-analysis";
import { useLiveCalls } from "./use-live-calls";
import { Dashboard } from "./dashboard";
import { Reception } from "./reception";
import { lazy, Suspense } from "react";
import { People, UnknownForwarder } from "./people";
import { watchUploads } from "./operator-recording";
import { useEffect, useState, type FormEvent, type ReactNode } from "react";
import {
  ChartColumn,
  BookOpen,
  Users,
  Activity,
  ArrowLeft,
  ArrowRight,
  AudioLines,
  Building2,
  Clock3,
  Download,
  FileAudio,
  History,
  LogOut,
  Phone,
  Plus,
  Radio,
  Search,
  Settings2,
  ShieldCheck,
  Upload,
} from "lucide-react";
import useSWR from "swr";
import axios from "axios";
import aspida from "@aspida/axios";
import generated from "./api/$api";
import type {
  CallRecord,
  Department,
  SettingsInput,
  Transcript,
} from "./api/@types";
import { Button } from "./components/ui/button";

const http = axios.create({ headers: { "X-Phone-Admin": "1" } });
const api = generated(aspida(http));
const OperatorPage = lazy(async () => ({
  default: (await import("./operator")).OperatorPage,
}));
const KnowledgePage = lazy(() => import("./knowledge"));

const routes = [
  { id: "dashboard", name: "ダッシュボード", icon: ChartColumn },
  { id: "live", name: "ライブ監視", icon: Radio },
  { id: "history", name: "受電履歴", icon: History },
  { id: "operator", name: "受電", icon: Phone },
  { id: "cases", name: "対応案件", icon: ListChecks },
  { id: "customers", name: "顧客管理", icon: Contact },
  { id: "notifications", name: "通知一覧", icon: BellRing },
  { id: "knowledge", name: "ナレッジ", icon: BookOpen },
  { id: "faq", name: "FAQ 不足分析", icon: MessagesSquare },
  { id: "quality", name: "応対品質分析", icon: Gauge },
  { id: "risk", name: "リスク分析", icon: TriangleAlert },
  { id: "departments", name: "部署", icon: Building2 },
  { id: "people", name: "個人別設定", icon: Users },
  { id: "center", name: "業務機能設定", icon: SlidersHorizontal },
  { id: "audit", name: "操作監査ログ", icon: ShieldCheck },
  { id: "settings", name: "設定", icon: Settings2 },
] as const;
type Route = (typeof routes)[number]["id"];

const headings: Partial<Record<Route, string>> = {
  live: "電話対応",
  cases: "業務管理",
  knowledge: "AI・品質管理",
  departments: "管理",
};
const localDate = (value?: string | null) =>
  value
    ? new Intl.DateTimeFormat("ja-JP", {
        dateStyle: "medium",
        timeStyle: "medium",
      }).format(new Date(value))
    : "—";
const ranges: Record<string, string> = {
  received: "保存済み",
  missing: "欠落",
  sent: "送信済み・再生未確認",
  played: "再生確認済み",
  cleared: "割り込み・再生未確認",
};

export function App() {
  const identity = useSWR("identity", () => api.api.identity.$get(), {
    shouldRetryOnError: false,
  });
  const operatorId = identity.data?.operatorId;
  useEffect(
    () => (operatorId ? watchUploads(operatorId) : undefined),
    [operatorId],
  );
  const [source, setSource] = useState<DraftSource>();
  const [route, setRoute] = useState<Route>(
    () =>
      routes.find((item) => "#" + item.id === location.hash.split("/")[0])
        ?.id ?? "live",
  );

  useEffect(() => {
    function update() {
      if (location.hash !== "#knowledge") setSource(undefined);
      setRoute(
        routes.find((item) => "#" + item.id === location.hash.split("/")[0])
          ?.id ?? "live",
      );
    }
    window.addEventListener("hashchange", update);
    return () => window.removeEventListener("hashchange", update);
  }, []);

  const { data: center } = useCenter(
    !!identity.data &&
      (identity.data.canEdit || !["audit", "center"].includes(route)),
  );
  if (!identity.data) {
    return (
      <main className="login">
        <div className="login-card">
          <div className="brand-icon">
            <Phone size={22} />
          </div>
          <h1>電話アシスタント</h1>
          {identity.isLoading ? (
            <p aria-live="polite">接続を確認しています…</p>
          ) : axios.isAxiosError(identity.error) &&
            identity.error.response?.status === 403 ? (
            <p role="alert">管理画面へのアクセス権限がありません。</p>
          ) : (
            <>
              <p>社内アカウントでサインインしてください。</p>
              <Button asChild>
                <a href="/auth/sign-in">
                  <ShieldCheck size={17} /> Entra ID でサインイン
                </a>
              </Button>
            </>
          )}
        </div>
      </main>
    );
  }

  const selected = routes.find((item) => item.id === route)!;
  return (
    <div className="shell">
      <aside className="sidebar">
        <div className="brand">
          <div className="brand-icon">
            <Phone size={20} />
          </div>
          <span>
            電話アシスタント <small>管理コンソール</small>
          </span>
        </div>
        <nav aria-label="管理メニュー">
          {routes
            .filter(
              (item) =>
                !["audit", "center"].includes(item.id) ||
                identity.data?.canEdit,
            )
            .map(({ id, name, icon: Icon }) => (
              <Fragment key={id}>
                {headings[id] && (
                  <span className="group-label">{headings[id]}</span>
                )}
                <a
                  href={"#" + id}
                  aria-current={id === route ? "page" : undefined}
                >
                  <Icon size={19} />
                  {name}
                </a>
              </Fragment>
            ))}
        </nav>
        <div className="account">
          <span>{identity.data.name}</span>
          <button
            type="button"
            title="サインアウト"
            aria-label="サインアウト"
            onClick={async () => {
              await http.post("/auth/sign-out");
              await identity.mutate(undefined, { revalidate: false });
            }}
          >
            <LogOut size={17} />
          </button>
        </div>
      </aside>
      <main className="workspace">
        <header className="top">
          <div className="heading-icon">
            <selected.icon size={24} />
          </div>
          <h1>{selected.name}</h1>
          {center?.features.includes("notifications") && <Bell />}
        </header>
        {route === "center" &&
          (identity.data.canEdit ? (
            <Center />
          ) : (
            <p role="alert">編集権限が必要です。</p>
          ))}
        {route === "cases" && <Cases />}
        {route === "customers" && <Customers />}
        {route === "notifications" && <Notifications />}
        {["faq", "quality", "risk"].includes(route) && (
          <Insights
            key={route}
            page={route}
            create={
              identity.data.canEdit
                ? (draft) => {
                    setSource(draft);
                    location.hash = "knowledge";
                  }
                : undefined
            }
          />
        )}
        {route === "dashboard" && (
          <div className="dashboard stack">
            {center?.features.includes("cases") && <CaseSummary />}
            {center?.features.some((f) =>
              ["repeat", "fallback"].includes(f),
            ) && (
              <ActivitySummary repeat={center.features.includes("repeat")} />
            )}
            {center?.features.some((f) =>
              ["risk", "quality", "emotion", "faq", "languages"].includes(f),
            ) && <Insights page="summary" />}
            <Dashboard
              load={() => api.api.dashboard.$get()}
              loadLive={() => api.api.live.$get()}
            />
          </div>
        )}
        {route === "live" && <Live />}
        {route === "history" && (
          <HistoryPage
            create={
              identity.data.canEdit
                ? (draft) => {
                    setSource(draft);
                    location.hash = "knowledge";
                  }
                : undefined
            }
          />
        )}
        {route === "audit" &&
          (identity.data.canEdit ? (
            <Audit
              load={(before) => api.api.audit.$get({ query: { before } })}
            />
          ) : (
            <p role="alert">操作監査ログの閲覧には編集権限が必要です。</p>
          ))}
        {route === "operator" && (
          <Suspense fallback={<p>受電画面を読み込み中…</p>}>
            <OperatorPage />
          </Suspense>
        )}
        {(route === "settings" ||
          route === "people" ||
          route === "knowledge" ||
          route === "departments") && (
          <Configuration
            key={route}
            source={
              route === "knowledge" && identity.data.canEdit
                ? source
                : undefined
            }
            clearSource={() => setSource(undefined)}
            mode={route}
            editable={identity.data.canEdit === true}
          />
        )}
      </main>
    </div>
  );
}

function Empty({
  icon,
  title,
  children,
}: {
  icon: ReactNode;
  title: string;
  children?: ReactNode;
}) {
  return (
    <div className="empty">
      <span>{icon}</span>
      <h2>{title}</h2>
      {children && <p>{children}</p>}
    </div>
  );
}

function Status({ value }: { value: string }) {
  return (
    <span
      className={
        "status " +
        (value === "answering" ||
        value === "completed" ||
        value === "transferred"
          ? "good"
          : value === "interrupted"
            ? "alert"
            : "")
      }
    >
      {statuses[value] ?? value}
    </span>
  );
}

function Live() {
  const { data: center } = useCenter();
  const { data, error, connection } = useLiveCalls(() => api.api.live.$get());
  const [selected, setSelected] = useState<string>();
  const [now, setNow] = useState(Date.now);
  useEffect(() => {
    const clock = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(clock);
  }, []);

  const features = center?.features ?? [];
  const enabled = features.some((f) =>
    ["risk", "emotion", "assist", "languages"].includes(f),
  );
  const analysis = useSWR(
    enabled && data?.length ? "/api/insights/live" : null,
    () => api.api.insights.live.$get(),
    { refreshInterval: 5000 },
  );
  const rows = new Map(analysis.data?.map((row) => [row.id, row]));
  const high = features.includes("risk")
    ? data?.filter((call) => liveRisk(call, rows.get(call.id)) === "高").length
    : 0;
  const current = data?.find((call) => call.id === selected) ?? data?.[0];
  const elapsed = current
    ? Math.max(0, Math.floor((now - Date.parse(current.started)) / 1000))
    : 0;
  const duration =
    Math.floor(elapsed / 60) + ":" + String(elapsed % 60).padStart(2, "0");
  return (
    <>
      <div className="metrics">
        <div className="panel metric">
          <Phone size={20} />
          <div>
            応答中<strong>{data?.length ?? "—"}</strong>
          </div>
        </div>
        <div className="panel metric">
          <ArrowRight size={20} />
          <div>
            転送中
            <strong>
              {data?.filter((call) => call.status === "transferring").length ??
                "—"}
            </strong>
          </div>
        </div>
        <div className="panel metric">
          <Activity size={20} />
          <div>
            イベント配信
            <strong className="connection">
              <i className={connection === "接続済み" ? "connected" : ""} />
              {connection}
            </strong>
          </div>
        </div>
      </div>
      <div className="panel section">
        <div className="section-head">
          <h2>進行中の通話</h2>
          <span className="inline">
            {!!high && (
              <span className="risk" data-risk="高">
                高リスク {high}件
              </span>
            )}
            <span className="subtle">{data?.length ?? 0} 件</span>
          </span>
        </div>
        {error ? (
          <p role="alert" className="message">
            通話状態を取得できませんでした。
          </p>
        ) : !data ? (
          <p className="message">読み込み中…</p>
        ) : data.length === 0 ? (
          <Empty icon={<Phone size={28} />} title="進行中の通話はありません" />
        ) : (
          <div className="call-layout">
            <div className="call-list">
              {data.map((call) => (
                <button
                  key={call.id}
                  className={current?.id === call.id ? "active-call" : ""}
                  aria-pressed={current?.id === call.id}
                  onClick={() => setSelected(call.id)}
                >
                  <span className="call-line">
                    <strong>{call.from}</strong>
                    <Status value={call.status ?? "starting"} />
                  </span>
                  {enabled && (
                    <CallSignals
                      call={call}
                      row={rows.get(call.id)}
                      features={features}
                    />
                  )}
                </button>
              ))}
            </div>
            {current && (
              <div className="call-content">
                <div className="section-head">
                  <h3>{current.from}</h3>
                  <span className="inline">
                    <Clock3 size={16} />
                    {duration}
                  </span>
                </div>
                {current.id && !current.id.startsWith("console-") && (
                  <>
                    {center?.features.includes("takeover") && (
                      <Takeover id={current.id} />
                    )}
                    {center?.features.some((f) =>
                      ["customers", "repeat", "cases"].includes(f),
                    ) && <CallerInfo id={current.id} />}
                  </>
                )}
                {enabled && (
                  <LiveAnalysis
                    call={current}
                    row={rows.get(current.id)}
                    failed={!!analysis.error}
                    features={features}
                  />
                )}
                <CallTimeline call={current} live />
                <h4 className="live-transcript-title">
                  <AudioLines size={16} />
                  文字起こし
                </h4>
                <Transcripts items={current.transcripts ?? []} />
                <Transfers items={current.transfers ?? []} />
              </div>
            )}
          </div>
        )}
      </div>
    </>
  );
}

const mailLabels: Record<string, string> = {
  pending: "送信待ち",
  checking: "送信確認中",
  accepted: "送信受付済",
  sent: "送信済",
  failed: "送信失敗",
  unknown: "結果不明",
};
function Risk({
  risk,
  state,
}: {
  risk?: string | null;
  state?: string | null;
}) {
  return (
    <span className="risk" data-risk={risk}>
      {risk ??
        (state === "pending"
          ? "評価中"
          : state === "failed"
            ? "評価失敗"
            : state === "insufficient"
              ? "情報不足"
              : "未評価")}
    </span>
  );
}
// 終話後10分間は別の端末から担当者の録音が届くことがある。
function canReceiveRecording(ended?: string | null) {
  return !!ended && Date.now() < Date.parse(ended) + 10 * 60_000;
}

function HistoryPage({ create }: { create?: (source: DraftSource) => void }) {
  const { data: center } = useCenter();
  const [id, setId] = useState<string | undefined>(
    () =>
      /^#history\/(CA[a-f0-9]{32}|NT[a-zA-Z0-9_-]{1,128})$/i.exec(
        location.hash,
      )?.[1],
  );
  const [offset, setOffset] = useState(0);
  const [filters, setFilters] = useState({
    q: "",
    number: "",
    status: "",
    department: "",
    person: "",
    risk: "",
    from: "",
    to: "",
  });
  const history = useSWR(
    ["history", filters, offset],
    () =>
      api.api.calls.$get({
        query: {
          q: filters.q || undefined,
          number: filters.number || undefined,
          status: filters.status || undefined,
          person: filters.person || undefined,
          risk: filters.risk || undefined,
          department: filters.department || undefined,
          from: filters.from ? new Date(filters.from).toISOString() : undefined,
          to: filters.to ? new Date(filters.to).toISOString() : undefined,
          offset,
        },
      }),
    {
      refreshInterval: (current) =>
        current?.items.some(
          (item) =>
            canReceiveRecording(item.ended) ||
            item.analysisState === "pending" ||
            item.mailState === "pending" ||
            item.mailState === "checking",
        )
          ? 15000
          : 0,
    },
  );
  const detail = useSWR(
    id ? ["call", id] : null,
    ([, call]) => api.api.calls._id(call).$get(),
    {
      refreshInterval: (current) =>
        current?.recordingReady &&
        !(
          current.record &&
          current.segments?.some(
            (s) =>
              s.operatorAudio &&
              (canReceiveRecording(current.ended) ||
                (s.available && !s.transcriptionStatus)),
          )
        ) &&
        current.analysisState !== "pending" &&
        !["pending", "checking"].includes(current.mailState ?? "")
          ? 0
          : 5000,
    },
  );

  if (id) {
    const call = detail.data;
    return (
      <div className="stack">
        <Button
          variant="outline"
          className="self-start"
          onClick={() => {
            setId(undefined);
            location.hash = "history";
          }}
        >
          <ArrowLeft size={16} />
          履歴へ戻る
        </Button>
        {detail.error ? (
          <p role="alert">通話を取得できませんでした。</p>
        ) : !call ? (
          <p>読み込み中…</p>
        ) : (
          <>
            <section className="panel section">
              <div className="section-head">
                <h2>{call.from}</h2>
                <Status value={call.status ?? "completed"} />
              </div>
              <div className="message stack">
                <p>
                  着信 {localDate(call.started)} 終了 {localDate(call.ended)}
                </p>
                <p>
                  担当者 {call.personName ?? "共通応対"} 転送元
                  {call.forwardedFrom ?? "不明"} メール
                  {mailLabels[call.mailState ?? ""] ?? "対象外"}
                </p>
                <h2>AI 通話要約</h2>
                {call.assessment?.summary ? (
                  <div className="stack rounded-lg bg-blue-50 p-4">
                    <p className="whitespace-pre-wrap">
                      {call.assessment.summary}
                    </p>
                    <p>発信者 {call.assessment.caller}</p>
                    <p>折り返し {call.assessment.callback}</p>
                  </div>
                ) : (
                  <p className="subtle">
                    {call.analysisState === "pending"
                      ? "要約を作成中です。"
                      : call.analysisState === "failed"
                        ? "要約の作成に失敗しました。"
                        : call.analysisState === "insufficient"
                          ? "要約に必要な発話が不足しています。"
                          : "要約はありません。"}
                  </p>
                )}
                <h2>
                  リスク評価（AI 分析）{" "}
                  <Risk
                    risk={call.assessment?.risk}
                    state={call.analysisState}
                  />
                </h2>
                {call.assessment && (
                  <>
                    <p>判定理由 {call.assessment.reason}</p>
                    <p>推奨対応 {call.assessment.advice}</p>
                  </>
                )}
                <p>
                  設定版 {call.publicationId} ナレッジ版 {call.knowledgeVersion}
                </p>
                {call.knowledgeIds && call.knowledgeIds.length > 0 && (
                  <p>参照ナレッジ {call.knowledgeIds.join("、")}</p>
                )}
              </div>
            </section>
            <CallTimeline call={call} />
            <section className="panel section">
              <div className="section-head">
                <h2>
                  <FileAudio size={20} /> 録音・接続状況
                </h2>
                {call.partial && <span className="status alert">部分録音</span>}
              </div>
              <div className="message stack">
                {call.recordingReady === false && call.ended && (
                  <p>録音を復元中です。</p>
                )}
                {call.record &&
                  call.recordingReady &&
                  call.segments
                    ?.filter((segment) => segment.available)
                    .map((segment, index) => (
                      <div key={segment.id + (segment.playbackRevision ?? "")}>
                        <div className="flex flex-wrap items-center justify-between gap-2 mb-2">
                          <p>
                            {segment.operatorAudio
                              ? "担当者区間"
                              : "AI 応答区間"}{" "}
                            {index + 1} {localDate(segment.started)}
                          </p>
                          <Button
                            asChild
                            variant="outline"
                            className="size-10 p-0"
                          >
                            <a
                              download
                              title="音声ファイルダウンロード"
                              aria-label={`区間 ${index + 1} の音声ファイルダウンロード`}
                              href={`/api/calls/${encodeURIComponent(call.id)}/recordings/${encodeURIComponent(segment.id)}?download=true`}
                            >
                              <Download size={20} aria-hidden="true" />
                            </a>
                          </Button>
                        </div>
                        {segment.transcriptionStatus === "missing" && (
                          <p>
                            文字起こしの記録欠落（Azure Speech
                            の接続先が未設定）。録音は再生できます。
                          </p>
                        )}
                        {segment.transcriptionStatus === "failed" && (
                          <p>担当者区間の文字起こしに失敗しました。</p>
                        )}
                        <audio
                          className="w-full"
                          controls
                          preload="none"
                          src={
                            "/api/calls/" +
                            encodeURIComponent(call.id) +
                            "/recordings/" +
                            encodeURIComponent(segment.id) +
                            (segment.playbackRevision
                              ? "?revision=" +
                                encodeURIComponent(segment.playbackRevision)
                              : "")
                          }
                        />
                      </div>
                    ))}
                {call.record &&
                  call.recordingReady &&
                  call.segments?.some(
                    (s) => s.operatorAudio && !s.available,
                  ) && <p>担当者区間の録音に欠落があります。</p>}
                {call.disconnects?.map((item) => (
                  <p
                    key={JSON.stringify([
                      item.segment,
                      item.at,
                      item.connection,
                      item.reason,
                    ])}
                  >
                    {localDate(item.at)} {item.connection} {item.reason}
                  </p>
                ))}
                {call.ranges && call.ranges.length > 0 && (
                  <details>
                    <summary>保存範囲と再生確認</summary>
                    <ul className="range-list">
                      {call.ranges.map((item) => (
                        <li
                          key={JSON.stringify([
                            item.track,
                            item.from,
                            item.to,
                            item.kind,
                          ])}
                        >
                          {localDate(item.from)} → {localDate(item.to)}{" "}
                          {item.track === "caller"
                            ? "発信者"
                            : item.track === "operator"
                              ? "担当者"
                              : "AI"}{" "}
                          {ranges[item.kind] ?? item.kind}
                        </li>
                      ))}
                    </ul>
                  </details>
                )}
              </div>
            </section>
            <section className="panel section">
              <div className="section-head">
                <h2>文字起こし</h2>
              </div>
              <div className="message">
                <Transcripts items={call.transcripts ?? []} />
              </div>
            </section>
            {center?.features.some((f) =>
              ["customers", "repeat", "cases"].includes(f),
            ) && <CallerInfo id={id} />}
            {center?.features.some((f) =>
              [
                "risk",
                "quality",
                "emotion",
                "faq",
                "languages",
                "promises",
                "callback",
              ].includes(f),
            ) && <LiveInsights id={id} canEdit={!!create} />}
            {create && <KnowledgeSource call={call} create={create} />}
            <Transfers items={call.transfers ?? []} />
          </>
        )}
      </div>
    );
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    const value = (name: string) => String(form.get(name) ?? "");
    setOffset(0);
    setFilters({
      q: value("q").trim(),
      number: value("number"),
      status: value("status"),
      department: value("department"),
      person: value("person"),
      risk: value("risk"),
      from: value("from"),
      to: value("to"),
    });
  }
  return (
    <div className="stack">
      <form className="panel filters" onSubmit={submit}>
        <label>
          全文検索
          <input
            name="q"
            maxLength={200}
            defaultValue={filters.q}
            placeholder="文字起こし・要約（空白で AND）"
          />
        </label>
        <label>
          担当者
          <input name="person" defaultValue={filters.person} />
        </label>
        <label>
          リスク
          <select name="risk" defaultValue={filters.risk}>
            <option value="">すべて</option>
            {["高", "中", "低"].map((level) => (
              <option key={level}>{level}</option>
            ))}
          </select>
        </label>
        <label>
          電話番号
          <input
            name="number"
            defaultValue={filters.number}
            placeholder="090-1234-5678"
          />
        </label>
        <label>
          結果
          <select name="status" defaultValue={filters.status}>
            <option value="">すべて</option>
            {Object.entries(statuses).map(([value, label]) => (
              <option value={value} key={value}>
                {label}
              </option>
            ))}
          </select>
        </label>
        <label>
          転送先部署
          <input name="department" defaultValue={filters.department} />
        </label>
        <label>
          開始日時
          <input
            name="from"
            type="datetime-local"
            defaultValue={filters.from}
          />
        </label>
        <label>
          終了日時
          <input name="to" type="datetime-local" defaultValue={filters.to} />
        </label>
        <Button>
          <Search size={16} />
          絞り込む
        </Button>
      </form>
      <section className="panel section">
        <div className="section-head">
          <h2>受電一覧</h2>
          <span className="subtle">{history.data?.total ?? 0} 件</span>
        </div>
        {history.error ? (
          <p role="alert" className="message">
            受電履歴を取得できませんでした。
          </p>
        ) : !history.data ? (
          <p className="message">読み込み中…</p>
        ) : !history.data.items.length ? (
          <Empty
            icon={<History size={28} />}
            title="該当する受電履歴はありません"
          />
        ) : (
          <div className="overflow-x-auto">
            <table>
              <thead>
                <tr>
                  <th>着信日時</th>
                  <th>電話番号</th>
                  <th>結果</th>
                  <th>担当者</th>
                  <th>AI 通話要約</th>
                  <th>リスク</th>
                  <th>メール</th>
                  <th>転送先</th>
                  <th>詳細</th>
                </tr>
              </thead>
              <tbody>
                {history.data.items.map((call) => (
                  <tr key={call.id}>
                    <td>{localDate(call.started)}</td>
                    <td>{call.from}</td>
                    <td>
                      <Status value={call.status} />{" "}
                      {call.partial && (
                        <span className="status alert">部分録音</span>
                      )}
                    </td>
                    <td>{call.personName ?? "—"}</td>
                    <td className="call-summary">{call.summary ?? "—"}</td>
                    <td>
                      <Risk risk={call.risk} state={call.analysisState} />
                    </td>
                    <td>{mailLabels[call.mailState ?? ""] ?? "—"}</td>
                    <td>{call.department ?? "—"}</td>
                    <td>
                      <Button variant="ghost" onClick={() => setId(call.id)}>
                        開く <ArrowRight size={15} />
                      </Button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
        {!!history.data && Number(history.data.total) > 50 && (
          <div className="section-head justify-end">
            <Button
              variant="outline"
              disabled={offset === 0}
              onClick={() => setOffset(offset - 50)}
            >
              前へ
            </Button>
            <Button
              variant="outline"
              disabled={offset + 50 >= Number(history.data.total)}
              onClick={() => setOffset(offset + 50)}
            >
              次へ
            </Button>
          </div>
        )}
      </section>
    </div>
  );
}

function Transcripts({ items }: { items: Transcript[] }) {
  return items.length === 0 ? (
    <p className="subtle transcript-empty">
      <AudioLines size={17} />
      文字起こしはまだありません。
    </p>
  ) : (
    <ol className="transcripts">
      {items.map((item) => (
        <li
          key={JSON.stringify([
            item.segment,
            item.speaker,
            item.at,
            item.until,
          ])}
        >
          <span>
            {item.speaker === "caller"
              ? "発信者"
              : item.speaker === "operator"
                ? "担当者"
                : "AI"}{" "}
            <time>{localDate(item.at)}</time>
          </span>
          <p>{item.text}</p>
        </li>
      ))}
    </ol>
  );
}

function Transfers({ items }: { items: NonNullable<CallRecord["transfers"]> }) {
  if (items.length === 0) return null;
  return (
    <section className="panel section">
      <div className="section-head">
        <h2>転送結果</h2>
      </div>
      <ul className="message stack">
        {items.map((item) => (
          <li key={item.id}>
            {item.name} {item.number} <Status value={item.result} />{" "}
            {localDate(item.ended ?? item.started)}
            {item.ntt?.resumed && <p>AI 復帰 {localDate(item.ntt.resumed)}</p>}
            {(item.ntt?.phase === "alert" ||
              Number(item.ntt?.failures ?? 0) >= 6) && (
              <p role="alert">
                回線の状態を確認できません。契約先の通話状況を確認してください。
              </p>
            )}
            <p>{item.purpose}</p>
          </li>
        ))}
      </ul>
    </section>
  );
}

function Configuration({
  source,
  clearSource,
  mode,
  editable,
}: {
  source?: DraftSource;
  mode: "knowledge" | "people" | "departments" | "settings";
  editable: boolean;
  clearSource: () => void;
}) {
  const current = useSWR("settings", () => api.api.settings.$get(), {
    // 根拠の通話を別タブで開いた後も、編集中の下書きを新しい公開版で置き換えない。
    revalidateOnFocus: mode !== "knowledge",
    revalidateOnReconnect: mode !== "knowledge",
  });
  if (current.error) return <p role="alert">設定を取得できませんでした。</p>;
  if (!current.data) return <p>読み込み中…</p>;
  const publication = current.data;
  return (
    <Editor
      key={publication.id}
      clearSource={clearSource}
      source={source}
      initial={publication.settings}
      version={publication.id}
      agent={publication.agentVersion}
      mode={mode}
      editable={editable}
      onSave={async (settings) => {
        await current.mutate(
          api.api.settings.$put({
            body: { expected: publication.id, settings },
          }),
          false,
        );
      }}
    />
  );
}

function Editor({
  source,
  clearSource,
  initial,
  version,
  agent,
  mode,
  editable,
  onSave,
}: {
  initial: SettingsInput;
  version: string;
  agent: string;
  source?: DraftSource;
  mode: "knowledge" | "people" | "departments" | "settings";
  editable: boolean;
  clearSource: () => void;
  onSave: (settings: SettingsInput) => Promise<void>;
}) {
  const { data: route } = useSWR(
    mode === "departments" || mode === "settings" ? "/operator/config" : null,
    async (url: string) =>
      (
        await http.get<{
          browser: boolean;
          enabled: boolean;
          external: boolean;
          recordingConfigured: boolean;
          nttRecoveryUnavailable: boolean;
        }>(url)
      ).data,
  );
  const [draft, setDraft] = useState(initial);
  const [error, setError] = useState("");
  const [saving, setSaving] = useState(false);
  const change = <K extends keyof SettingsInput>(
    field: K,
    value: SettingsInput[K],
  ) => setDraft((old) => ({ ...old, [field]: value }));
  function update(id: string, patch: Partial<Department>) {
    setDraft((old) => ({
      ...old,
      departments: old.departments.map((dep) =>
        dep.id === id ? { ...dep, ...patch } : dep,
      ),
    }));
  }
  async function save(event: FormEvent) {
    event.preventDefault();
    setSaving(true);
    setError("");
    try {
      if (mode === "knowledge") {
        await onSave(draft);
        return;
      }
      await onSave({
        ...draft,
        allowedNumbers: draft.allowedNumbers
          ?.map((n) => n.trim())
          .filter(Boolean),
        blockedNumbers: draft.blockedNumbers
          ?.map((n) => n.trim())
          .filter(Boolean),
        departments: draft.departments.map((department) => ({
          ...department,
          operators: department.operators
            ?.map((id) => id.trim())
            .filter(Boolean),
        })),
      });
    } catch (failure) {
      setError(
        axios.isAxiosError(failure)
          ? (failure.response?.data?.detail ?? "公開できませんでした。")
          : "公開できませんでした。",
      );
    } finally {
      setSaving(false);
    }
  }
  if (mode === "knowledge") {
    return (
      <Suspense fallback={<p>読み込み中…</p>}>
        <KnowledgePage
          publicationId={version}
          loadProposals={() => api.api.proposals.$get()}
          reviewProposal={(body) => api.api.proposals.review.$post({ body })}
          clearSource={clearSource}
          source={source}
          csv={draft.knowledgeCsv}
          dirty={draft.knowledgeCsv !== initial.knowledgeCsv}
          editable={editable}
          saving={saving}
          error={error}
          onPublish={save}
          onChange={(csv) => change("knowledgeCsv", csv)}
        />
      </Suspense>
    );
  }
  return (
    <form className="stack" onSubmit={save}>
      <div className="panel section-head">
        <div>
          <strong>公開版</strong>{" "}
          <span className="subtle">
            {version === "initial" ? "初期設定" : version.slice(0, 8)}
            {agent && " Live " + agent}
          </span>
        </div>
        {editable && (
          <Button disabled={saving} type="submit">
            <Upload size={16} />
            {saving ? "公開中…" : "公開する"}
          </Button>
        )}
      </div>
      {error && (
        <div role="alert" className="error">
          {error}
        </div>
      )}
      {mode === "people" ? (
        <>
          <UnknownForwarder
            fallback={draft.unknownForwarder}
            changeFallback={(rules) => change("unknownForwarder", rules)}
            editable={editable}
            saving={saving}
            hasPeople={!!draft.people?.length}
          />
          <People
            people={draft.people ?? []}
            change={(people) => change("people", people)}
            editable={editable}
            saving={saving}
          />
        </>
      ) : (
        <fieldset disabled={!editable || saving} className="stack">
          {mode === "departments" ? (
            <section className="panel section">
              <div className="section-head">
                <h2>転送先の部署</h2>
                {editable && (
                  <Button
                    type="button"
                    variant="outline"
                    onClick={() =>
                      change("departments", [
                        ...draft.departments,
                        {
                          id: crypto.randomUUID(),
                          name: "",
                          description: "",
                          examples: [],
                          number: "",
                          enabled: true,
                        },
                      ])
                    }
                  >
                    <Plus size={16} />
                    部署を追加
                  </Button>
                )}
              </div>
              {!draft.departments.length && (
                <Empty
                  icon={<Building2 size={28} />}
                  title="部署はまだ登録されていません"
                />
              )}
              {draft.departments.map((dep) => (
                <div className="message department" key={dep.id}>
                  <div className="form-grid">
                    <label>
                      部署名
                      <input
                        value={dep.name}
                        required
                        onChange={(e) =>
                          update(dep.id, { name: e.target.value })
                        }
                      />
                    </label>
                    <label>
                      転送先番号
                      <input
                        type="tel"
                        value={dep.number}
                        placeholder="03-1234-5678"
                        required={dep.enabled && !dep.webReception}

                        onChange={(e) =>
                          update(dep.id, { number: e.target.value })
                        }
                      />
                    </label>
                    <label className="check">
                      <input
                        type="checkbox"
                        checked={dep.webReception ?? false}
                        onChange={(e) =>
                          update(dep.id, { webReception: e.target.checked })
                        }
                      />
                      Web 受電
                    </label>
                    {dep.webReception && dep.enabled && (
                      <p className="full">
                        {!route
                          ? "受電設定を確認できません。"
                          : route.browser
                            ? route.enabled
                              ? "WebRTC で受電します。待機者なし・障害時は AI に戻ります。"
                              : "WebRTC の設定を確認してください。外線には転送しません。"
                            : route.external && dep.number
                              ? "WebRTC はオフです。公開後、有効な番号へ外線転送します（通話料が発生します）。"
                              : "WebRTC はオフです。外線転送が利用できない部署は候補から外れます。"}
                      </p>
                    )}
                    <label className="full">
                      受電・電話転送引き継ぎ担当者の登録用 ID（1行につき1人）
                      <textarea
                        value={dep.operators?.join("\n") ?? ""}
                        onChange={(e) =>
                          update(dep.id, {
                            operators: e.target.value.split("\n"),
                          })
                        }
                      />
                    </label>
                    <label className="full">
                      担当する業務
                      <textarea
                        value={dep.description}
                        required
                        onChange={(e) =>
                          update(dep.id, { description: e.target.value })
                        }
                      />
                    </label>
                    <label className="full">
                      問い合わせ例（1行につき1件）
                      <textarea
                        value={dep.examples.join("\n")}
                        onChange={(e) =>
                          update(dep.id, {
                            examples: e.target.value.split("\n"),
                          })
                        }
                      />
                    </label>
                    <label className="check">
                      <input
                        type="checkbox"
                        checked={dep.enabled}
                        onChange={(e) =>
                          update(dep.id, { enabled: e.target.checked })
                        }
                      />
                      転送を有効にする
                    </label>
                    {editable && (
                      <Button
                        className="justify-self-end"
                        type="button"
                        variant="ghost"
                        onClick={() =>
                          change(
                            "departments",
                            draft.departments.filter((d) => d.id !== dep.id),
                          )
                        }
                      >
                        削除
                      </Button>
                    )}
                  </div>
                </div>
              ))}
            </section>
          ) : (
            <>
              <section className="panel section">
                <div className="section-head">
                  <h2>プロンプトとナレッジ</h2>
                </div>
                <div className="message stack">
                  <FileEditor
                    name="prompts.yaml"
                    accept=".yaml,.yml"
                    value={draft.promptsYaml}
                    onChange={(value) => change("promptsYaml", value)}
                  />
                  <FileEditor
                    name="knowledge.csv"
                    accept=".csv"
                    value={draft.knowledgeCsv}
                    onChange={(value) => change("knowledgeCsv", value)}
                  />
                </div>
              </section>
              <Reception draft={draft} change={change} editable={editable} />
              <section className="panel section">
                <div className="section-head">
                  <h2>営業時間と案内</h2>
                </div>
                <div className="message form-grid">
                  <label className="full">
                    着信時の案内
                    <textarea
                      required
                      value={draft.notice}
                      onChange={(e) => change("notice", e.target.value)}
                    />
                  </label>
                  <label className="full">
                    時間外の案内
                    <textarea
                      required
                      value={draft.closedMessage}
                      onChange={(e) => change("closedMessage", e.target.value)}
                    />
                  </label>
                  <label>
                    開始時刻
                    <input
                      type="time"
                      value={draft.hours.opens.slice(0, 5)}
                      onChange={(e) =>
                        change("hours", {
                          ...draft.hours,
                          opens: e.target.value + ":00",
                        })
                      }
                      required
                    />
                  </label>
                  <label>
                    終了時刻
                    <input
                      type="time"
                      value={draft.hours.closes.slice(0, 5)}
                      onChange={(e) =>
                        change("hours", {
                          ...draft.hours,
                          closes: e.target.value + ":00",
                        })
                      }
                      required
                    />
                  </label>
                  <label>
                    タイムゾーン
                    <input
                      value={draft.hours.timeZone}
                      onChange={(e) =>
                        change("hours", {
                          ...draft.hours,
                          timeZone: e.target.value,
                        })
                      }
                      required
                    />
                  </label>
                  <div className="days">
                    {["日", "月", "火", "水", "木", "金", "土"].map(
                      (day, n) => (
                        <label key={day} className="check">
                          <input
                            type="checkbox"
                            checked={draft.hours.days.includes(n)}
                            onChange={(e) =>
                              change("hours", {
                                ...draft.hours,
                                days: e.target.checked
                                  ? [...draft.hours.days, n]
                                  : draft.hours.days.filter((d) => d !== n),
                              })
                            }
                          />
                          {day}
                        </label>
                      ),
                    )}
                  </div>
                </div>
              </section>
              <section className="panel section">
                <div className="section-head">
                  <h2>録音と保存期間</h2>
                </div>
                <div className="message form-grid">
                  <label className="check full">
                    <input
                      type="checkbox"
                      checked={draft.record}
                      onChange={(e) => change("record", e.target.checked)}
                    />
                    AI と担当者の応答を録音する
                  </label>
                  {route?.recordingConfigured === false && (
                    <p role="status" className="full">
                      Blob Storage
                      が未設定のため、録音設定がオンでも音声は保存されません。AI
                      の文字起こしは継続します。
                    </p>
                  )}
                  {route?.nttRecoveryUnavailable && (
                    <p className="full">
                      共有 Cosmos DB または Blob Storage が未設定のため、NTT
                      音声の自動復旧は無効です。
                    </p>
                  )}
                  <label>
                    保存期間（日）
                    <input
                      type="number"
                      min="1"
                      max="30"
                      value={draft.retentionDays}
                      onChange={(e) =>
                        change("retentionDays", e.target.valueAsNumber)
                      }
                      required
                    />
                  </label>
                  <label>
                    保存間隔（秒）
                    <input
                      type="number"
                      min="1"
                      max="5"
                      value={draft.segmentSeconds}
                      onChange={(e) =>
                        change("segmentSeconds", e.target.valueAsNumber)
                      }
                      required
                    />
                  </label>
                </div>
              </section>
            </>
          )}
        </fieldset>
      )}
    </form>
  );
}

function FileEditor({
  name,
  accept,
  value,
  onChange,
}: {
  name: string;
  accept: string;
  value: string;
  onChange: (value: string) => void;
}) {
  const [error, setError] = useState("");
  return (
    <div className="stack">
      <label>
        {name}
        <textarea
          className="code"
          rows={6}
          value={value}
          onChange={(e) => onChange(e.target.value)}
          spellCheck={false}
          required
        />
      </label>
      <label>
        ファイルを選択
        <input
          type="file"
          accept={accept}
          onChange={async (event) => {
            const file = event.target.files?.[0];
            if (file) {
              try {
                onChange(
                  new TextDecoder("utf-8", { fatal: true }).decode(
                    await file.arrayBuffer(),
                  ),
                );
                setError("");
              } catch {
                setError("UTF-8 のファイルを選択してください。");
              }
            }
          }}
        />
      </label>
      {error && (
        <p role="alert" className="error">
          {error}
        </p>
      )}
    </div>
  );
}
