import { useState } from "react";
import type { CallRecord } from "./api/@types";
import { Button } from "./components/ui/button";

export type DraftSource = { question: string; answer: string };

export function KnowledgeSource({
  call,
  create,
}: {
  call: CallRecord;
  create: (source: DraftSource) => void;
}) {
  const lines = [...(call.transcripts ?? [])]
    .filter((line) => line.text.trim())
    .sort((a, b) => Date.parse(a.at) - Date.parse(b.at));
  const questions = lines.filter((line) => line.speaker === "caller");
  const answers = lines.filter(
    (line) => line.speaker === "assistant" || line.speaker === "operator",
  );
  const [question, setQuestion] = useState<string>();
  const [answer, setAnswer] = useState<string>();
  const first =
    questions.find((line) => /[?？]/.test(line.text)) ?? questions[0];
  const lineId = (line: (typeof lines)[number]) =>
    JSON.stringify([line.segment, line.at, line.until, line.speaker]);
  const selected =
    question ??
    (first ? lineId(first) : call.assessment?.summary ? "summary" : "");
  const index = lines.findIndex((line) => lineId(line) === selected);
  const questionText =
    selected === "summary"
      ? (call.assessment?.summary ?? "")
      : (lines[index]?.text ?? "");
  const next =
    index < 0
      ? undefined
      : lines
          .slice(index + 1)
          .find(
            (line) =>
              line.speaker === "assistant" || line.speaker === "operator",
          );
  const response = answer ?? (next ? lineId(next) : "");
  const answerText =
    answers.find((line) => lineId(line) === response)?.text ?? "";
  if (!questions.length && !answers.length && !call.assessment?.summary)
    return null;
  return (
    <details className="panel section">
      <summary className="message cursor-pointer font-semibold">
        ナレッジ化支援
      </summary>
      <div className="message stack">
        <p className="subtle">
          発信者の質問と、その後の応答を候補にしています。取り込んだ内容は公開前に編集できます。
        </p>
        <label>
          質問の候補
          <select
            value={selected}
            onChange={(event) => {
              setQuestion(event.target.value);
              setAnswer(undefined);
            }}
          >
            <option value="">手入力する</option>
            {call.assessment?.summary && (
              <option value="summary">要約 · {call.assessment.summary}</option>
            )}
            {questions.map((line) => (
              <option key={lineId(line)} value={lineId(line)}>
                {line.text}
              </option>
            ))}
          </select>
        </label>
        <label>
          回答の候補
          <select
            value={response}
            onChange={(event) => setAnswer(event.target.value)}
          >
            <option value="">手入力する</option>
            {answers.map((line) => (
              <option key={lineId(line)} value={lineId(line)}>
                {line.speaker === "operator" ? "担当者" : "AI"} · {line.text}
              </option>
            ))}
          </select>
        </label>
        <Button
          className="self-start"
          onClick={() => create({ question: questionText, answer: answerText })}
        >
          ナレッジの下書きを作成
        </Button>
      </div>
    </details>
  );
}
