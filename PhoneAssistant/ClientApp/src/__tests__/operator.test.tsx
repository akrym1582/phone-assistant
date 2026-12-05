import "@testing-library/jest-dom/vitest";
import { act, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, expect, test, vi } from "vitest";
import { OperatorPage } from "../operator";

const connection = vi.hoisted(() => {
  const events: Record<string, (value: unknown) => void> = {};
  return {
    events,
    invoke: vi.fn(async (method: string, argument?: unknown) => {
      if (method === "Profile")
        return { id: "tenant/user", departments: ["sales"] };
      if (method === "SetWaiting") return argument ? ["sales"] : [];
      return null;
    }),
    on: (name: string, handler: (value: unknown) => void) => {
      events[name] = handler;
    },
    onclose: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    start: vi.fn(async () => undefined),
    stop: vi.fn(async () => undefined),
  };
});

vi.mock("@microsoft/signalr", () => ({
  HttpTransportType: { WebSockets: 1 },
  HubConnectionBuilder: class {
    withUrl() {
      return this;
    }
    withAutomaticReconnect() {
      return this;
    }
    build() {
      return connection;
    }
  },
}));

afterEach(() => {
  vi.unstubAllGlobals();
  Reflect.deleteProperty(navigator, "mediaDevices");
});

test("only shows incoming transfers while the operator is waiting", async () => {
  const stopMicrophone = vi.fn();
  Object.defineProperty(navigator, "mediaDevices", {
    configurable: true,
    value: {
      getUserMedia: vi.fn(async () => ({
        getTracks: () => [{ stop: stopMicrophone }],
      })),
    },
  });
  vi.stubGlobal(
    "AudioContext",
    class {
      audioWorklet = { addModule: vi.fn() };
      createMediaStreamSource = () => ({ connect: vi.fn() });
      resume = vi.fn();
      close = vi.fn();
    },
  );
  vi.stubGlobal(
    "AudioWorkletNode",
    class {
      connect = vi.fn();
      disconnect = vi.fn();
    },
  );
  const user = userEvent.setup();
  render(<OperatorPage />);
  await screen.findByText("tenant/user");
  const checkbox = screen.getByRole("checkbox", { name: "受電待機中" });
  expect(checkbox).not.toBeChecked();
  const call = {
    id: "attempt",
    department: "営業",
    purpose: "見積もり",
    expires: "",
  };
  act(() => connection.events.Incoming(call));
  expect(screen.queryByText("営業への着信")).toBeNull();

  await user.click(checkbox);
  expect(checkbox).toBeChecked();
  act(() => connection.events.Incoming(call));
  await user.click(screen.getByRole("button", { name: "応答" }));
  expect(connection.invoke).toHaveBeenCalledWith("Accept", "attempt");
  expect(await screen.findByRole("status")).toHaveTextContent("受付済み");

  await user.click(checkbox);
  expect(checkbox).not.toBeChecked();
  expect(stopMicrophone).toHaveBeenCalledOnce();
  act(() => connection.events.Incoming(call));
  expect(screen.queryByText("営業への着信")).toBeNull();
});
