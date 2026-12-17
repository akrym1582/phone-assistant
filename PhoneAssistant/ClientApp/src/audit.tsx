import { useState } from "react";
import useSWR from "swr";
import type { AuditEntry } from "./api/@types";
import { Button } from "./components/ui/button";

const actions: Record<string, string> = {
  ConfigureCenter: "業務機能設定",
  SaveCase: "案件更新",
  SaveCustomer: "顧客更新",
  DeleteCustomer: "顧客削除",
  ReadNotification: "通知既読",
  Reanalyze: "再分析",
  TakeOver: "有人介入",
  Publish: "設定公開",
  History: "履歴検索",
  Detail: "通話詳細",
  Recording: "録音取得",
  Audit: "監査ログ閲覧",
};

const fields: Record<string, string> = {
  promptsYaml: "プロンプト",
  knowledgeCsv: "ナレッジ",
  departments: "部署",
  notice: "録音案内",
  hours: "営業時間",
  closedMessage: "時間外案内",
  record: "録音",
  retentionDays: "保存日数",
  segmentSeconds: "録音間隔",
  people: "個人別設定",
  unknownForwarder: "転送元が不明な場合",
  allowedNumbers: "許可リスト",
  blockedNumbers: "拒否リスト",
  closures: "休日・臨時休業",
};

export function Audit({
  load,
}: {
  load: (before?: string) => Promise<AuditEntry[]>;
}) {
  const [pages, setPages] = useState<string[]>([]);
  const before = pages.at(-1);
  const { data, error, mutate, isValidating } = useSWR(
    ["audit", before],
    () => load(before),
    { revalidateOnFocus: false },
  );
  const last = data?.at(-1);
  return (
    <section className="panel section">
      <div className="section-head flex-wrap">
        <h2>管理操作の記録</h2>
        <Button
          variant="outline"
          disabled={isValidating}
          onClick={() => (pages.length ? setPages([]) : void mutate())}
        >
          最新を表示
        </Button>
      </div>
      <p className="message subtle">
        過去90日間の記録です。自動更新や録音の分割取得も含みます。日時は端末の現地時間です。
      </p>
      {error ? (
        <p className="message error" role="alert">
          操作履歴を取得できませんでした。
        </p>
      ) : !data ? (
        <p className="message">読み込み中…</p>
      ) : !data.length ? (
        <p className="message">操作の記録はありません。</p>
      ) : (
        <div className="overflow-x-auto">
          <table>
            <thead>
              <tr>
                <th>日時</th>
                <th>利用者</th>
                <th>操作</th>
                <th>対象 ID</th>
                <th>結果</th>
              </tr>
            </thead>
            <tbody>
              {data.map((row) => {
                const status = Number(row.status);
                return (
                  <tr key={row.id}>
                    <td>{new Date(row.at).toLocaleString("ja-JP")}</td>
                    <td>
                      {row.actor}
                      {row.actorId && (
                        <div className="subtle">{row.actorId}</div>
                      )}
                    </td>
                    <td>
                      {actions[row.action] ?? row.action}
                      {row.changes?.length ? (
                        <div className="subtle">
                          {row.changes
                            .map((name) => fields[name] ?? name)
                            .join("、")}
                        </div>
                      ) : null}
                    </td>
                    <td className="break-all">{row.target ?? "—"}</td>
                    <td>
                      {!status
                        ? "未確定"
                        : status < 400
                          ? "成功"
                          : status === 403
                            ? "拒否"
                            : "失敗"}
                      {status > 0 && " (" + status + ")"}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      )}
      <div className="section-head justify-end">
        <Button
          variant="outline"
          disabled={!pages.length}
          onClick={() => setPages(pages.slice(0, -1))}
        >
          前へ
        </Button>
        <Button
          variant="outline"
          disabled={data?.length !== 50}
          onClick={() => last && setPages([...pages, last.id])}
        >
          次へ
        </Button>
      </div>
    </section>
  );
}
