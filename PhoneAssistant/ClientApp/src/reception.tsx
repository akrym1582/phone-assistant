import { useState } from "react";
import type { SettingsInput, Closure } from "./api/@types";
import { Button } from "./components/ui/button";

export function Reception({
  draft,
  change,
  editable,
}: {
  draft: SettingsInput;
  editable: boolean;
  change: <K extends keyof SettingsInput>(
    key: K,
    value: SettingsInput[K],
  ) => void;
}) {
  const periods = draft.closures ?? [];
  const [keys, setKeys] = useState(() =>
    periods.map(() => crypto.randomUUID()),
  );
  function update(index: number, patch: Partial<Closure>) {
    change(
      "closures",
      periods.map((item, i) => (i === index ? { ...item, ...patch } : item)),
    );
  }
  return (
    <>
      <section className="panel section">
        <div className="section-head">
          <h2>着信許可・拒否</h2>
        </div>
        <div className="message stack">
          <p className="subtle">
            発信元を1行に1番号、国内形式または +
            で始まる国際形式で入力します。許可リストを空にすると拒否番号以外を受け付けます。許可リストに登録すると、非通知を含めリスト外の着信を拒否します。
          </p>
          <div className="form-grid">
            {(["allowedNumbers", "blockedNumbers"] as const).map((key) => (
              <label key={key}>
                {key === "allowedNumbers" ? "許可リスト" : "拒否リスト"}
                <textarea
                  rows={4}
                  value={draft[key]?.join("\n") ?? ""}
                  onChange={(e) => change(key, e.target.value.split("\n"))}
                />
              </label>
            ))}
          </div>
        </div>
      </section>
      <section className="panel section">
        <div className="section-head flex-wrap">
          <h2>休日・臨時休業</h2>
          {editable && (
            <Button
              type="button"
              variant="outline"
              onClick={() => {
                setKeys([...keys, crypto.randomUUID()]);
                change("closures", [
                  ...periods,
                  { start: "", end: "", message: "" },
                ]);
              }}
            >
              休業日を追加
            </Button>
          )}
        </div>
        <div className="message stack">
          <p className="subtle">
            開始日から終了日まで終日休業します（{draft.hours.timeZone}
            ）。祝日も日付で登録できます。案内を空欄にすると時間外の案内を使います。
          </p>
          {periods.map(({ start, end, message }, i) => (
            <div
              key={keys[i]}
              className="form-grid border-t border-slate-200 pt-4"
            >
              <label>
                休業開始日
                <input
                  type="date"
                  required
                  value={start}
                  onChange={(e) =>
                    update(i, {
                      start: e.target.value,
                      end: !end || end === start ? e.target.value : end,
                    })
                  }
                />
              </label>
              <label>
                休業終了日
                <input
                  type="date"
                  required
                  min={start}
                  value={end}
                  onChange={(e) => update(i, { end: e.target.value })}
                />
              </label>
              <label className="full">
                休業中の案内
                <textarea
                  value={message}
                  onChange={(e) => update(i, { message: e.target.value })}
                />
              </label>
              {editable && (
                <Button
                  type="button"
                  variant="outline"
                  onClick={() => {
                    setKeys(keys.filter((key) => key !== keys[i]));
                    change(
                      "closures",
                      periods.filter((_, index) => index !== i),
                    );
                  }}
                >
                  休業日を削除
                </Button>
              )}
            </div>
          ))}
        </div>
      </section>
    </>
  );
}
