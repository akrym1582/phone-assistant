import { useState, type FormEvent } from "react";
import { ArrowLeft, ExternalLink, Lightbulb } from "lucide-react";
import axios from "axios";
import type {
  KnowledgeProposal,
  ProposalMeasure,
  ReviewProposal,
} from "./api/@types";
import { Button } from "./components/ui/button";
import "./knowledge-proposals.css";

function percentage(value: number | string, total: number | string) {
  return Number(total)
    ? new Intl.NumberFormat("ja-JP", {
        style: "percent",
        maximumFractionDigits: 1,
      }).format(Number(value) / Number(total))
    : "—";
}

const states = ["すべて", "新規", "保留", "採用", "修正", "却下", "公開済み"];

export function ProposalOverview({
  items,
  open,
  saving,
}: {
  items: KnowledgeProposal[];
  open: (item: KnowledgeProposal) => void;
  saving: boolean;
}) {
  const [status, setStatus] = useState(states[0]);
  const sorted = items
    .filter((item) => status === states[0] || item.status === status)
    .sort(
      (a, b) =>
        Number(b.urgent) - Number(a.urgent) ||
        Date.parse(b.last) - Date.parse(a.last),
    );
  const urgent = items.filter(
    (item) => item.urgent && ["新規", "保留"].includes(item.status),
  ).length;
  return (
    <details className="panel proposal-list">
      <summary className="message">
        <Lightbulb size={18} aria-hidden="true" /> 改善候補
        <span className="subtle">直近30日 · {items.length} 件</span>
        {!!urgent && (
          <span className="proposal-warning">優先確認 {urgent} 件</span>
        )}
      </summary>
      <div className="proposal-toolbar">
        <label>
          審査状況
          <select
            value={status}
            onChange={(event) => setStatus(event.target.value)}
          >
            {states.map((value) => (
              <option key={value}>{value}</option>
            ))}
          </select>
        </label>
        <span className="subtle">
          未解決率は対象通話数に対する未解決の通話数の割合です。
        </span>
      </div>
      {!sorted.length && (
        <p className="message subtle">該当する改善候補はありません。</p>
      )}
      {sorted.map((item) => (
        <article key={item.id} className="proposal-row">
          <div>
            <div className="proposal-tags">
              {item.urgent && (
                <span className="proposal-warning">重大な誤案内の疑い</span>
              )}
              <span className="proposal-kind">{item.kind}</span>
              <span>
                {item.department || "部署未指定"} ·{" "}
                {item.language || "言語不明"}
              </span>
              <span>審査状況 {item.status}</span>
            </div>
            <h3>{item.question}</h3>
            <p className="subtle">
              {item.reasons.join(" ・ ")} · 最終発生{" "}
              {new Date(item.last).toLocaleDateString("ja-JP")}
            </p>
          </div>
          <div>
            <strong>
              {item.count} / {item.total} 通話
            </strong>
            <p className="subtle">
              未解決率 {percentage(item.count, item.total)}
            </p>
          </div>
          <Button
            type="button"
            variant="outline"
            disabled={saving}
            onClick={() => open(item)}
          >
            {item.status === "公開済み" ? "効果を確認" : "審査する"}
          </Button>
        </article>
      ))}
    </details>
  );
}

function Outcomes({
  before,
  after,
}: {
  before: ProposalMeasure;
  after: ProposalMeasure;
}) {
  const metrics = [
    ["対象通話数", (m: ProposalMeasure) => m.total + " 件"],
    ["未解決率", (m: ProposalMeasure) => percentage(m.unresolved, m.total)],
    [
      "不要転送率",
      (m: ProposalMeasure) => percentage(m.unnecessaryTransfers, m.total),
    ],
    ["誤案内の疑い", (m: ProposalMeasure) => m.misinformation + " 件"],
    ["有人対応必須", (m: ProposalMeasure) => m.humanRequired + " 件"],
  ] as const;
  return (
    <table className="proposal-effects">
      <caption>同じ用件の公開前後の比較</caption>
      <thead>
        <tr>
          <th scope="col">指標</th>
          <th scope="col">公開前</th>
          <th scope="col">公開後</th>
        </tr>
      </thead>
      <tbody>
        {metrics.map(([name, display]) => (
          <tr key={name}>
            <th scope="row">{name}</th>
            <td>{display(before)}</td>
            <td>{display(after)}</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

function Evidence({ item }: { item: KnowledgeProposal }) {
  return (
    <details className="proposal-evidence">
      <summary>根拠の通話（{item.evidence.length} 件）</summary>
      <p className="subtle">
        発話または検索の時刻を表示します。採用 ID は AI
        が回答に使ったと報告した項目です。
      </p>
      {item.evidence.map((entry) => (
        <div key={entry.callId}>
          <a
            href={"#history/" + encodeURIComponent(entry.callId)}
            target="_blank"
            rel="noopener noreferrer"
          >
            {new Date(entry.at).toLocaleString("ja-JP")}{" "}
            <ExternalLink size={14} aria-label="受電履歴を別タブで開く" />
          </a>
          <span>
            {entry.reason} · 公開版 {entry.publicationId}
          </span>
          <span>検索候補 ID {entry.candidates.join("、") || "なし"}</span>
          <span>採用 ID {entry.used.join("、") || "なし"}</span>
        </div>
      ))}
    </details>
  );
}

export type ProposalChanges = {
  targetId: string;
  question: string;
  answer: string;
  removeIds: string[];
  update: boolean;
};

export function ProposalReview({
  item,
  current,
  publicationId,
  prepare,
  review,
  close,
}: {
  item: KnowledgeProposal;
  current?: KnowledgeProposal;
  publicationId: string;
  prepare: (changes: ProposalChanges) => string;
  review: (body: ReviewProposal) => Promise<void>;
  close: () => void;
}) {
  const [existing, setExisting] = useState(
    () =>
      item.existing.find((k) => k.id === item.targetId)?.id ||
      (item.kind === "修正" && item.existing.length === 1
        ? item.existing[0].id
        : ""),
  );
  const [newId, setNewId] = useState(item.targetId || "");
  const [removeIds, setRemoveIds] = useState<string[]>([]);
  const [question, setQuestion] = useState(item.question);
  const [answer, setAnswer] = useState(item.answer);
  const [scenario, setScenario] = useState(
    () => item.scenarioYaml || "- " + JSON.stringify(item.question),
  );
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState("");
  const targetId = existing || newId.trim();
  const modified =
    question.trim() !== item.question ||
    (item.answer ? answer.trim() !== item.answer : !!existing);
  const published = item.status === "公開済み";

  async function decide(status: "採用" | "修正" | "保留" | "却下") {
    setError("");
    setSaving(true);
    try {
      const apply = status === "採用" || status === "修正";
      const changes = {
        targetId,
        question: question.trim(),
        answer: answer.trim(),
        removeIds,
        update: !!existing,
      };
      await review({
        id: item.id,
        version: item.version,
        publicationId,
        status,
        question: apply ? changes.question : item.question,
        answer: apply ? changes.answer : item.answer,
        targetId: apply ? targetId : "",
        draftCsv: apply ? prepare(changes) : "",
        scenarioYaml: apply ? scenario.trim() : "",
      });
    } catch (e) {
      const response = axios.isAxiosError(e) ? e.response : undefined;
      setError(
        response?.status === 409
          ? "公開版、根拠の通話または候補が変更されました。入力内容を控えてから最新の画面を読み直してください。"
          : response?.status === 400 && typeof response.data === "string"
            ? response.data
            : e instanceof Error && !axios.isAxiosError(e)
              ? e.message
              : "審査結果を保存できませんでした。入力内容と権限を確認してください。",
      );
    } finally {
      setSaving(false);
    }
  }
  function submit(event: FormEvent) {
    event.preventDefault();
    void decide(modified ? "修正" : "採用");
  }
  return (
    <section className="panel section proposal-review">
      <div className="section-head flex-wrap">
        <h2>改善候補の{published ? "効果" : "審査"}</h2>
        <Button
          type="button"
          variant="outline"
          disabled={saving}
          onClick={close}
        >
          <ArrowLeft size={16} />
          一覧へ戻る
        </Button>
      </div>
      <div className="message stack">
        <div className="proposal-tags">
          <span className="proposal-kind">{item.kind}</span>
          <span>
            {item.department} · {item.language}
          </span>
          <span>{item.reasons.join(" ・ ")}</span>
          {item.urgent && (
            <span className="proposal-warning">重大な誤案内の疑い</span>
          )}
        </div>
        <h3>{item.question}</h3>
        {current && <Evidence item={current} />}
        {!current || current.version !== item.version ? (
          <p role="alert" className="error">
            候補が更新されたか、根拠を取得できなくなりました。一覧へ戻って確認してください。
          </p>
        ) : published ? (
          <Outcomes before={current.before} after={current.after} />
        ) : (
          <form onSubmit={submit}>
            <fieldset className="stack" disabled={saving}>
              <div className="proposal-compare">
                <section>
                  <h3>既存のナレッジ</h3>
                  {item.existing.length === 0 && (
                    <p className="subtle">関連する既存回答はありません。</p>
                  )}
                  {item.existing.map((k) => (
                    <article key={k.id} data-selected={k.id === existing}>
                      <span className="subtle">
                        ID {k.id} · {k.category}
                      </span>
                      <strong>{k.question}</strong>
                      <p>{k.answer}</p>
                      {item.kind === "統合" &&
                        existing &&
                        k.id !== existing && (
                          <label className="check">
                            <input
                              type="checkbox"
                              checked={removeIds.includes(k.id)}
                              onChange={(e) =>
                                setRemoveIds(
                                  e.target.checked
                                    ? [...removeIds, k.id]
                                    : removeIds.filter((id) => id !== k.id),
                                )
                              }
                            />
                            統合時に {k.id} を下書きから削除
                          </label>
                        )}
                    </article>
                  ))}
                </section>
                <section>
                  <h3>改善案</h3>
                  {!!item.existing.length && (
                    <label>
                      反映先
                      <select
                        value={existing}
                        onChange={(e) => {
                          setExisting(e.target.value);
                          setRemoveIds([]);
                        }}
                      >
                        <option value="">新しい項目を追加</option>
                        {item.existing.map((k) => (
                          <option key={k.id} value={k.id}>
                            {k.id} を更新
                          </option>
                        ))}
                      </select>
                    </label>
                  )}
                  {!existing && (
                    <label>
                      新規 ID
                      <input
                        required
                        value={newId}
                        onChange={(e) => setNewId(e.target.value)}
                      />
                    </label>
                  )}
                  <label>
                    質問
                    <textarea
                      required
                      maxLength={500}
                      value={question}
                      onChange={(e) => setQuestion(e.target.value)}
                    />
                  </label>
                  <label>
                    回答
                    <textarea
                      required
                      rows={4}
                      maxLength={4000}
                      value={answer}
                      onChange={(e) => setAnswer(e.target.value)}
                      placeholder="公式資料で確認した回答を入力してください"
                    />
                  </label>
                  <label>
                    検索テスト（YAML）
                    <textarea
                      required
                      maxLength={8000}
                      value={scenario}
                      onChange={(e) => setScenario(e.target.value)}
                    />
                  </label>
                  <p className="subtle">
                    発話ごとに対象 ID
                    が上位5件に入るかを下書きで検証します。実際の転送や通知は行いません。
                  </p>
                </section>
              </div>
              <p>
                個人情報や個別の契約条件を除き、回答の根拠を確認してください。下書きへの反映後に公開操作が必要です。
              </p>
              {error && (
                <p role="alert" className="error">
                  {error}
                </p>
              )}
              <div className="proposal-actions">
                <Button
                  type="button"
                  variant="ghost"
                  onClick={() => void decide("却下")}
                >
                  却下
                </Button>
                <Button
                  type="button"
                  variant="outline"
                  onClick={() => void decide("保留")}
                >
                  保留
                </Button>
                <Button type="submit">
                  {saving
                    ? "保存中…"
                    : modified
                      ? "修正して下書きに反映"
                      : "採用して下書きに反映"}
                </Button>
              </div>
            </fieldset>
          </form>
        )}
      </div>
    </section>
  );
}
