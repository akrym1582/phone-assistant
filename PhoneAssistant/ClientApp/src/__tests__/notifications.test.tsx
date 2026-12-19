import "@testing-library/jest-dom/vitest";
import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { SWRConfig } from "swr";
import { afterEach, expect, it, vi } from "vitest";
import { Bell, Notifications } from "../notifications";

const http = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn() }));
vi.mock("axios", () => ({ default: { create: () => http } }));
afterEach(cleanup);

it("既読操作に失敗しても再試行で通知一覧とベルが更新され、関連する案件と通話を参照できる", async () => {
  let read = false;
  http.get.mockImplementation(async () => ({
    data: {
      enabled: true,
      unread: read ? 0 : 1,
      items: [
        {
          id: "receipt",
          title: "折り返し依頼",
          created: "2026-04-12T06:00:00Z",
          caseId: "case1",
          callId: "call1",
          state: "accepted",
          read,
        },
      ],
    },
  }));
  http.post.mockRejectedValueOnce(new Error("offline"));
  http.post.mockImplementation(async () => {
    read = true;
  });
  render(
    <SWRConfig value={{ provider: () => new Map() }}>
      <Bell />
      <Notifications />
    </SWRConfig>,
  );
  expect(await screen.findByLabelText("通知一覧 未読1件")).toHaveAttribute(
    "href",
    "#notifications",
  );
  expect(screen.getByText("対応案件")).toHaveAttribute("href", "#cases/case1");
  expect(screen.getByText("受電履歴")).toHaveAttribute(
    "href",
    "#history/call1",
  );
  await userEvent.click(screen.getByRole("button", { name: "既読にする" }));
  expect(await screen.findByRole("alert")).toHaveClass("p-4");
  expect(screen.getByLabelText("通知一覧 未読1件")).toBeInTheDocument();
  await userEvent.click(screen.getByRole("button", { name: "既読にする" }));
  expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  expect(await screen.findByLabelText("通知一覧 未読0件")).toBeInTheDocument();
  expect(http.post).toHaveBeenCalledWith("/api/notifications/receipt/read");
});
