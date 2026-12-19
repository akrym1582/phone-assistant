import "@testing-library/jest-dom/vitest";
import { act, cleanup, render, screen } from "@testing-library/react";
import axios from "axios";
import { afterEach, expect, test, vi } from "vitest";
import { Handoffs } from "../handoffs";
import { connectOperator } from "../operator-wire";
import type { AudioSession } from "../operator-audio";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

test("転送時の申告と確認済み情報を分け、再認可を失うと原文を消す", async () => {
  vi.useFakeTimers();
  const brief = {
    attempt: "a",
    department: "営業",
    purpose: "見積もり",
    reason: "発信者の転送希望",
    heard: [0],
    guidance: [],
    corrections: [],
    pending: [],
    sources: [
      {
        segment: "s",
        at: "2026-10-20T01:30:00Z",
        speaker: "caller",
        text: "10個ほしい",
      },
    ],
    knowledge: ["order-1"],
    analyzed: false,
  };
  const get = vi
    .spyOn(axios, "get")
    .mockResolvedValueOnce({ data: [brief], status: 200 })
    .mockResolvedValueOnce({ data: [], status: 200 });
  await act(async () => {
    render(<Handoffs attempt="a" />);
  });
  expect(get).toHaveBeenCalledWith(
    "/api/operator/handoffs",
    expect.objectContaining({ params: { attempt: "a" } }),
  );
  expect(screen.getByText("本人確認は未実施")).toBeVisible();
  expect(screen.getByText("聞き取り済み（自己申告）")).toBeVisible();
  expect(screen.getByText("営業に接続済み")).toBeVisible();
  expect(screen.getByText("order-1")).toBeVisible();
  expect(screen.getByText("直近の発話", { exact: false })).toBeVisible();
  await act(async () => {
    await vi.advanceTimersByTimeAsync(2600);
  });
  expect(screen.queryByText(/見積もり/)).toBeNull();
  expect(screen.queryByText(/10個ほしい/)).toBeNull();
});

test("登録に失敗した場合は発信を要求しない", async () => {
  const post = vi.spyOn(axios, "post").mockRejectedValue(new Error("disabled"));
  const finished = vi.fn();
  const wire = connectOperator(
    "a",
    "ticket",
    { bind: vi.fn() } as unknown as AudioSession,
    { connected: vi.fn(), notice: vi.fn(), finished },
  );
  await vi.waitFor(() => expect(finished).toHaveBeenCalledOnce());
  expect(post).toHaveBeenCalledOnce();
  expect(post.mock.calls[0][0]).toBe("/operator/token/a");
  wire.close();
});
