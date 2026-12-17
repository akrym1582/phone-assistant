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

test("切断後は別チケットで再接続し、旧ソケットからの音声を捨てる", async () => {
  vi.useFakeTimers();
  const sockets: Wire[] = [];
  class Wire {
    constructor() {
      sockets.push(this);
    }
    static OPEN = 1;
    readyState = Wire.OPEN;
    onopen?: () => void;
    onmessage?: (event: { data: ArrayBuffer }) => void;
    onclose?: (event: { code: number }) => void;
    send = vi.fn();
    close = vi.fn();
  }
  vi.stubGlobal("WebSocket", Wire);
  const post = vi
    .spyOn(axios, "post")
    .mockResolvedValueOnce({ data: { ticket: "renewed" } });
  const port = { postMessage: vi.fn(), onmessage: null };
  const session = { node: { port } } as unknown as AudioSession;
  const events = { connected: vi.fn(), retrying: vi.fn(), finished: vi.fn() };
  const control = connectOperator("abc", "first", session, events);
  sockets[0].onopen?.();
  expect(sockets[0].send).toHaveBeenLastCalledWith("first");
  sockets[0].onclose?.({ code: 1006 });
  await vi.advanceTimersByTimeAsync(310);
  expect(post).toHaveBeenCalledTimes(1);
  sockets[1].onopen?.();
  expect(sockets[1].send).toHaveBeenLastCalledWith("renewed");
  sockets[0].onmessage?.({ data: new ArrayBuffer(320) });
  expect(events.connected).not.toHaveBeenCalled();
  sockets[1].onmessage?.({ data: new ArrayBuffer(320) });
  expect(events.connected).toHaveBeenCalledOnce();
  control.end();
  sockets[1].onclose?.({ code: 1006 });
  await vi.advanceTimersByTimeAsync(320);
  expect(events.finished).toHaveBeenCalledOnce();
  expect(post).toHaveBeenCalledTimes(1);
});
