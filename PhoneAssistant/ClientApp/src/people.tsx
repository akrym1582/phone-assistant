import { useState } from "react";
import { Plus } from "lucide-react";
import type { Person, SettingsInput } from "./api/@types";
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
                  と部署転送が両方オフなら伝言のみ受け付けます。無効にした場合は「転送元が不明な場合」の設定を使います。リスクは会話内容から判定します。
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

export function UnknownForwarder({
  fallback,
  changeFallback,
  editable,
  saving,
  hasPeople,
}: {
  fallback: SettingsInput["unknownForwarder"];
  changeFallback: (rules: SettingsInput["unknownForwarder"]) => void;
  editable: boolean;
  saving: boolean;
  hasPeople: boolean;
}) {
  const rules = {
    allowQa: fallback?.allowQa ?? true,
    allowTransfer: fallback?.allowTransfer ?? !hasPeople,
    notify: fallback?.notify ?? true,
    email: fallback?.email ?? "",
  };
  return (
    <section className="panel section">
      <div className="section-head">
        <h2>転送元が不明な場合</h2>
        {editable && fallback && (
          <Button
            type="button"
            variant="outline"
            disabled={saving}
            onClick={() => changeFallback(null)}
          >
            既定に戻す
          </Button>
        )}
      </div>
      <fieldset className="message form-grid" disabled={!editable || saving}>
        <p className="full subtle">
          転送元が未通知・未登録・無効の場合や、複数の候補がある場合に適用します。有効な個人設定が一致するときは、そちらを優先します。
        </p>
        {switches.map(
          ([key, label]) =>
            key !== "enabled" && (
              <label className="check" key={key}>
                <input
                  type="checkbox"
                  aria-label={`転送元不明時の${label}`}
                  checked={rules[key]}
                  onChange={(e) =>
                    changeFallback({ ...rules, [key]: e.target.checked })
                  }
                />
                {label}
              </label>
            ),
        )}
        <label className="full">
          転送元不明時の報告先メールアドレス
          <input
            type="email"
            placeholder="reception@example.com"
            value={rules.email}
            onChange={(e) =>
              changeFallback({ ...rules, email: e.target.value })
            }
          />
        </label>
        <p className="full subtle">
          {fallback
            ? "公開後は個人設定の件数が変わっても上記の設定を使います。"
            : "既定では QA 対応とメール報告がオンです。部署転送は個人設定が一件もない場合のみオンです。"}
          {rules.notify && !rules.email.trim() && (
            <strong>
              {" "}
              管理者の報告先メールアドレスが空欄のため、報告メールは送信されません。
            </strong>
          )}
          {rules.notify &&
            " 報告には発信者の連絡先と用件が含まれます。受信を許可された宛先を指定してください。"}
        </p>
      </fieldset>
    </section>
  );
}
