import { useState } from "react";
import { Plus } from "lucide-react";
import type { Person } from "./api/@types";
import { Button } from "./components/ui/button";

const switches = [
  ["enabled", "有効"],
  ["allowQa", "QA対応"],
  ["allowTransfer", "部署転送"],
  ["notify", "メール報告"],
] as const;

export function People({
  people,
  change,
  editable,
  saving,
}: {
  people: Person[];
  change: (people: Person[]) => void;
  editable: boolean;
  saving: boolean;
}) {
  const [query, setQuery] = useState("");
  const [keys, setKeys] = useState(() => people.map(() => crypto.randomUUID()));
  const [open, setOpen] = useState<string>();
  const matches = people
    .map((p, i) => ({ p, i }))
    .filter(({ p }) =>
      [p.name, p.number, p.email].some((v) =>
        v.toLowerCase().includes(query.trim().toLowerCase()),
      ),
    );
  function update(index: number, patch: Partial<Person>) {
    change(
      people.map((person, i) =>
        i === index ? { ...person, ...patch } : person,
      ),
    );
  }
  return (
    <section className="panel section">
      <div className="section-head">
        <h2>転送元ごとの応対</h2>
        {editable && (
          <Button
            type="button"
            disabled={saving}
            onClick={() => {
              const id = crypto.randomUUID();
              setKeys([...keys, id]);
              setOpen(id);
              setQuery("");
              change([
                ...people,
                {
                  name: "",
                  number: "",
                  email: "",
                  greeting: "",
                  prompt: "",
                  allowQa: false,
                  allowTransfer: false,
                  notify: true,
                  enabled: true,
                },
              ]);
            }}
          >
            <Plus size={16} />
            個人を追加
          </Button>
        )}
      </div>
      <div className="message stack">
        <p className="subtle">
          発信者からの電話を転送する本人の番号を登録します。公開後の着信から反映されます。
        </p>
        <label>
          個人を検索
          <input
            type="search"
            placeholder="氏名・転送元番号・メールアドレス"
            value={query}
            onChange={(e) => setQuery(e.target.value)}
          />
        </label>
        {!matches.length && (
          <p>
            {people.length
              ? "一致する個人設定がありません。"
              : "個人設定はまだありません。"}
          </p>
        )}
        {matches.map(({ p, i }) => (
          <div key={keys[i]} className="person stack">
            <button
              className="person-row"
              type="button"
              aria-expanded={open === keys[i]}
              onClick={() => setOpen(open === keys[i] ? undefined : keys[i])}
            >
              <strong>{p.name || "新規登録"}</strong>
              <span>{p.number}</span>
              <span>{p.email}</span>
              {switches.map(([k, label]) => (
                <span key={k} className={p[k] ? "status" : "subtle"}>
                  {label} {p[k] ? "ON" : "OFF"}
                </span>
              ))}
            </button>
            {open === keys[i] && (
              <fieldset className="form-grid" disabled={!editable || saving}>
                <label>
                  氏名
                  <input
                    required
                    value={p.name}
                    onChange={(e) => update(i, { name: e.target.value })}
                  />
                </label>
                <label>
                  転送元電話番号
                  <input
                    type="tel"
                    required
                    placeholder="090-1234-5678"
                    value={p.number}
                    onChange={(e) => update(i, { number: e.target.value })}
                  />
                </label>
                <label className="full">
                  報告先メールアドレス
                  <input
                    type="email"
                    required
                    value={p.email}
                    onChange={(e) => update(i, { email: e.target.value })}
                  />
                </label>
                {switches.map(([k, label]) => (
                  <label key={k} className="check">
                    <input
                      type="checkbox"
                      checked={p[k]}
                      onChange={(e) => update(i, { [k]: e.target.checked })}
                    />
                    {label}
                  </label>
                ))}
                <p className="full subtle">
                  挨拶とカスタムプロンプトの <code>{"{name}"}</code>{" "}
                  は本人の氏名に置き換わります。QA
                  と部署転送が両方オフなら伝言のみ受け付けます。無効・未登録・転送元未通知の場合は質問を受け付け、個人宛てのメールは送りません。リスクは会話内容から判定します。
                </p>
                <label className="full">
                  最初の挨拶
                  <input
                    placeholder="{name}はただいま電話に出られません。ご用件をお聞かせください。"
                    value={p.greeting}
                    onChange={(e) => update(i, { greeting: e.target.value })}
                  />
                </label>
                <label className="full">
                  カスタムプロンプト
                  <textarea
                    placeholder="共通の応対方針に追加する指示"
                    value={p.prompt}
                    onChange={(e) => update(i, { prompt: e.target.value })}
                  />
                </label>
                {editable && (
                  <Button
                    type="button"
                    variant="outline"
                    onClick={() => {
                      setKeys(keys.filter((k) => k !== keys[i]));
                      change(people.filter((person) => person !== p));
                      setOpen(undefined);
                    }}
                  >
                    個人設定を削除
                  </Button>
                )}
              </fieldset>
            )}
          </div>
        ))}
      </div>
    </section>
  );
}
