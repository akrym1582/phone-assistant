import "@testing-library/jest-dom/vitest";
import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, expect, test } from "vitest";
import { CallTimeline } from "../call-timeline";
import type { CallRecord, Transfer } from "../api/@types";

afterEach(cleanup);
const time = (seconds: number) =>
  new Date(
    Date.parse("2026-03-01T23:59:50+09:00") + seconds * 1000,
  ).toISOString();
const call: CallRecord = {
  id: "NTexample",
  from: "anonymous",
  publicationId: "1",
  knowledgeVersion: "1",
  started: time(0),
  record: false,
};
const transfer: Transfer = {
  id: "first",
  delegation: "d",
  toolCall: "t",
  departmentId: "sales",
  name: "営業",
  number: "050",
  purpose: "相談",
  started: time(5),
  result: "no-answer",
  ended: time(20),
};

test("録音なしでも複数の転送、AI 復帰と接続障害を時系列に表示する", () => {
  const issue = {
    segment: "s",
    at: time(21),
    connection: "AzureLive",
    reason: "切断",
  };
  render(
    <CallTimeline
      call={{
        ...call,
        ended: time(3662),
        status: "transferred",
        aiSessions: [
          { id: "b", started: time(23) },
          { id: "a", started: time(1), ended: time(4) },
        ],
        disconnects: [issue, issue],
        transfers: [
          {
            ...transfer,
            id: "second",
            webIdentity: "private",
            number: "",
            started: time(30),
            answered: time(42),
            ended: time(110),
            result: "completed",
          },
          {
            ...transfer,
            ntt: { phase: "done", deadline: time(20), resumed: time(22) },
          },
        ],
      }}
    />,
  );
  expect(
    screen
      .getAllByRole("listitem")
      .map((item) => item.querySelector("strong")?.textContent),
  ).toEqual([
    "着信",
    "AI 接続",
    "AI 接続終了",
    "転送開始",
    "転送結果 · 無応答",
    "接続・保存の問題",
    "AI 復帰案内",
    "AI 再接続",
    "転送開始",
    "担当者応答",
    "転送結果 · 完了",
    "終話",
  ]);
  expect(screen.getByText("営業（外線）")).toBeVisible();
  expect(screen.getByText("営業（外線） · 結果まで 00:15")).toBeVisible();
  expect(screen.getByText("営業（ブラウザー） · 応答待ち 00:12")).toBeVisible();
  expect(screen.getByText("営業（ブラウザー） · 通話 01:08")).toBeVisible();
  expect(screen.getByText("+01:01:02")).toBeVisible();
  expect(screen.queryByText(/private/)).toBeNull();
});
test("応答時刻が終了時刻で補われた場合と旧履歴の欠損を扱う", () => {
  render(
    <CallTimeline
      call={{
        ...call,
        transfers: [
          { ...transfer, result: "completed", answered: transfer.ended },
        ],
        aiSessions: [{ id: "bad", started: "invalid" }],
      }}
    />,
  );
  expect(screen.getByText("転送結果 · 完了")).toBeVisible();
  expect(screen.queryByText("担当者応答")).toBeNull();
  expect(screen.queryByText(/応答待ち|NaN|AI 接続|終話/)).toBeNull();
});
