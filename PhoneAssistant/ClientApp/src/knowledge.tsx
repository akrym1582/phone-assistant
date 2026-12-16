import type { DraftSource } from "./knowledge-source";
import { useMemo, useState, type FormEvent } from "react";
import { Plus } from "lucide-react";
import { parse } from "csv-parse/browser/esm/sync";
import { stringify } from "csv-stringify/browser/esm/sync";
import { Button } from "./components/ui/button";

const names = {
  id: "ID",
  category: "カテゴリ",
  question: "質問",
  answer: "回答",
  keywords: "キーワード",
};
const fields = Object.keys(names) as (keyof typeof names)[];
const pageSize = 20;
function normalize(text: string) {
  return text.normalize("NFKC").toLowerCase();
}

function readCsv(csv: string) {
  try {
    const [header, ...rows]: string[][] = parse(csv, {
      bom: true,
      trim: true,
      skip_empty_lines: true,
    });
    if (
      !header ||
      fields.some(
        (field) => header.filter((name) => name === field).length !== 1,
      )
    )
      return null;
    const columns = fields.map((field) => header.indexOf(field));
    const items = rows.map((row) => ({
      row,
      id: row[columns[0]],
      category: row[columns[1]],
      question: row[columns[2]],
      answer: row[columns[3]],
      keywords: row[columns[4]],
    }));
    return { header, columns, items };
  } catch {
    return null;
  }
}

type Entry = NonNullable<ReturnType<typeof readCsv>>["items"][number];

export default function KnowledgePage({
  source,
  clearSource,
  csv,
  dirty,
  editable,
  saving,
  error,
  onPublish,
  onChange,
}: {
  source?: DraftSource;
  clearSource: () => void;
  csv: string;
  dirty: boolean;
  editable: boolean;
  saving: boolean;
  error: string;
  onPublish: (event: FormEvent) => Promise<void>;
  onChange: (csv: string) => void;
}) {
  const data = useMemo(() => readCsv(csv), [csv]);
  const [query, setQuery] = useState("");
  const [category, setCategory] = useState("");
  const [page, setPage] = useState(0);
  const [edit, setEdit] = useState<{ original?: Entry; value: Entry } | null>(
    () =>
      source && data && editable
        ? {
            value: {
              row: Array(data.header.length).fill(""),
              id: "",
              category: "",
              keywords: "",
              ...source,
            },
          }
        : null,
  );
  const [problem, setProblem] = useState("");
  if (!data)
    return (
      <p role="alert" className="error">
        CSV を読み込めません。設定画面で knowledge.csv
        の列と引用符を確認してください。
      </p>
    );
  const { header, columns, items } = data;
  const categories = [
    ...new Set(items.map((item) => item.category).filter(Boolean)),
  ].sort((a, b) => a.localeCompare(b, "ja"));
  const terms = normalize(query).trim().split(/\s+/);
  const matches = items.filter(
    (item) =>
      (!category || item.category === category) &&
      terms.every((term) =>
        fields.some((f) => normalize(item[f]).includes(term)),
      ),
  );
  const pages = Math.max(1, Math.ceil(matches.length / pageSize));
  const current = Math.min(page, pages - 1);
  const start = current * pageSize;

  function apply(rows: string[][]) {
    const next = stringify([header, ...rows], { quoted_match: /^\s|\s$/ });
    if (next.length > 250000) {
      setProblem("CSV が25万文字を超えます。内容を短くしてください。");
      return;
    }
    onChange(next);
    clearSource();
    setEdit(null);
    setProblem("");
    setCategory("");
    setQuery("");
    setPage(0);
  }

  function submit(event: FormEvent) {
    event.preventDefault();
    if (!edit) return;
    const { original, value } = edit;
    if (!value.id.trim() || !value.question.trim() || !value.answer.trim()) {
      setProblem("ID、質問、回答を入力してください。");
      return;
    }
    if (
      items.some((item) => item !== original && item.id === value.id.trim())
    ) {
      setProblem("この ID は既に使われています。");
      return;
    }
    const row = [...value.row];
    fields.forEach((field, index) => {
      row[columns[index]] = field === "id" ? value.id.trim() : value[field];
    });
    const rows = items.map((item) => (item === original ? row : item.row));
    if (!original) rows.unshift(row);
    apply(rows);
  }

  return (
    <div className="stack">
      <form className="panel section-head" onSubmit={onPublish}>
        <strong>{dirty ? "未公開の変更があります" : "公開中のナレッジ"}</strong>
        {editable && (
          <Button type="submit" disabled={!dirty || saving || !!edit}>
            {saving ? "公開中…" : "公開する"}
          </Button>
        )}
      </form>
      {error && (
        <p className="error" role="alert">
          {error}
        </p>
      )}
      {edit ? (
        <form onSubmit={submit} className="panel section">
          <div className="section-head">
            <h2>{edit.original ? "ナレッジの編集" : "ナレッジの追加"}</h2>
          </div>
          {source && !edit.original && (
            <p className="message">
              通話から取り込んだ内容です。氏名・連絡先・個別の契約情報を削除し、回答の正確性を確認してください。
            </p>
          )}
          <div className="message form-grid">
            {fields.map((field) => {
              const props = {
                value: edit.value[field],
                required: field !== "category" && field !== "keywords",
                onChange: (
                  e: React.ChangeEvent<HTMLInputElement | HTMLTextAreaElement>,
                ) =>
                  setEdit({
                    ...edit,
                    value: { ...edit.value, [field]: e.target.value },
                  }),
              };
              return (
                <label
                  key={field}
                  className={
                    field === "category" || field === "id" ? "" : "full"
                  }
                >
                  {names[field]}
                  {props.required ? "（必須）" : ""}
                  {field === "answer" || field === "question" ? (
                    <textarea rows={field === "answer" ? 5 : 2} {...props} />
                  ) : (
                    <input {...props} />
                  )}
                </label>
              );
            })}
            {problem && (
              <p className="error full" role="alert">
                {problem}
              </p>
            )}
          </div>
          <div className="section-head">
            <Button
              type="button"
              variant="outline"
              onClick={() => {
                clearSource();
                setEdit(null);
                setProblem("");
              }}
            >
              キャンセル
            </Button>
            <Button type="submit">下書きに反映</Button>
          </div>
        </form>
      ) : (
        <section className="panel section">
          <div className="section-head flex-wrap">
            <h2>
              一覧{" "}
              <span className="subtle">
                {matches.length} / {items.length} 件
              </span>
            </h2>
            {editable && (
              <Button
                type="button"
                disabled={saving}
                onClick={() =>
                  setEdit({
                    value: {
                      row: Array(header.length).fill(""),
                      id: "",
                      category: "",
                      question: "",
                      answer: "",
                      keywords: "",
                    },
                  })
                }
              >
                <Plus size={16} />
                ナレッジを追加
              </Button>
            )}
          </div>
          <div className="form-grid message">
            <label>
              検索
              <input
                type="search"
                placeholder="ID・カテゴリ・質問・回答・キーワード"
                value={query}
                onChange={(e) => {
                  setQuery(e.target.value);
                  setPage(0);
                }}
              />
            </label>
            <label>
              カテゴリ
              <select
                value={category}
                onChange={(e) => {
                  setCategory(e.target.value);
                  setPage(0);
                }}
              >
                <option value="">すべて</option>
                {categories.map((name) => (
                  <option key={name}>{name}</option>
                ))}
              </select>
            </label>
          </div>
          {problem && (
            <p role="alert" className="error">
              {problem}
            </p>
          )}
          {!matches.length && (
            <p className="empty">
              {items.length
                ? "条件に一致するナレッジがありません。"
                : "ナレッジはまだ登録されていません。"}
            </p>
          )}
          {matches.slice(start, start + pageSize).map((item) => (
            <article
              key={item.id}
              className="border-t border-slate-200 message stack [overflow-wrap:anywhere]"
            >
              <div className="flex flex-wrap items-center justify-between gap-2">
                <span className="subtle">
                  ID {item.id} {item.category && " · " + item.category}
                </span>
                {editable && (
                  <div>
                    <Button
                      variant="outline"
                      disabled={saving}
                      onClick={() => setEdit({ original: item, value: item })}
                    >
                      編集
                    </Button>
                    <Button
                      variant="ghost"
                      disabled={saving}
                      onClick={() => {
                        if (
                          window.confirm(
                            "「" +
                              item.question +
                              "」を下書きから削除しますか？",
                          )
                        )
                          apply(
                            items
                              .filter((entry) => entry !== item)
                              .map((entry) => entry.row),
                          );
                      }}
                    >
                      削除
                    </Button>
                  </div>
                )}
              </div>
              <h3 className="font-semibold whitespace-pre-wrap">
                {item.question}
              </h3>
              <p className="whitespace-pre-wrap">{item.answer}</p>
              {item.keywords && (
                <p className="subtle">キーワード {item.keywords}</p>
              )}
            </article>
          ))}
          {pages > 1 && (
            <div className="section-head">
              <Button
                variant="outline"
                disabled={!current}
                onClick={() => setPage(current - 1)}
              >
                前へ
              </Button>
              {current + 1} / {pages}
              <Button
                variant="outline"
                disabled={current + 1 === pages}
                onClick={() => setPage(current + 1)}
              >
                次へ
              </Button>
            </div>
          )}
        </section>
      )}
    </div>
  );
}
