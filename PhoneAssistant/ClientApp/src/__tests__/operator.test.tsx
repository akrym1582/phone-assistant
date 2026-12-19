import "@testing-library/jest-dom/vitest";
import { act, cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, expect, test, vi } from "vitest";
import { OperatorPage } from "../operator";

const connection = vi.hoisted(() => {
  const events: Record<string, (value: unknown) => void> = {};
  return {
    events,
    invoke: vi.fn(
      async (method: string, argument?: unknown): Promise<unknown> => {
        if (method === "Profile")
          return { id: "tenant/user", enabled: true, departments: ["sales"] };
        if (method === "SetWaiting") return argument ? ["sales"] : [];
        return null;
      },
    ),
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
  cleanup();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  Reflect.deleteProperty(navigator, "mediaDevices");
});

function mockAudio() {
  const stopMicrophone = vi.fn();
  const getUserMedia = vi.fn(async () => {
    const track = { stop: stopMicrophone, readyState: "live" };
    return { getTracks: () => [track], getAudioTracks: () => [track] };
  });
  const media = Object.assign(new EventTarget(), {
    getUserMedia,
    enumerateDevices: vi.fn(async () => [
      { kind: "audioinput", deviceId: "headset-mic", label: "USB マイク" },
      { kind: "audiooutput", deviceId: "headset-out", label: "USB 出力" },
    ]),
  });
  Object.defineProperty(navigator, "mediaDevices", {
    configurable: true,
    value: media,
  });
  const gain = { value: 1 };
  const graph = {
    connect: vi.fn((node: unknown) => node),
    disconnect: vi.fn(),
  };
  const setSinkId = vi.fn(async () => undefined);
  const port = {
    postMessage: vi.fn(),
    onmessage: null as ((event: { data: ArrayBuffer }) => void) | null,
  };
  vi.stubGlobal(
    "AudioContext",
    class {
      audioWorklet = { addModule: vi.fn() };
      createMediaStreamSource = () => graph;
      createGain = () => ({ ...graph, gain });
      createAnalyser = () => ({ ...graph, fftSize: 0 });
      resume = vi.fn();
      close = vi.fn();
      setSinkId = setSinkId;
    },
  );
  vi.stubGlobal(
    "AudioWorkletNode",
    class {
      connect = graph.connect;
      disconnect = graph.disconnect;
      port = port;
    },
  );
  vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockReturnValue(null);
  return { stopMicrophone, media, gain, setSinkId, port };
}

test("only shows incoming transfers while the operator is waiting", async () => {
  const { stopMicrophone } = mockAudio();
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

test("redisplays the same pending invitation after waiting is resumed", async () => {
  mockAudio();
  const user = userEvent.setup();
  render(<OperatorPage />);
  await screen.findByText("tenant/user");
  const checkbox = screen.getByRole("checkbox", { name: "受電待機中" });
  const call = {
    id: "pending-attempt",
    department: "営業",
    purpose: "見積もり",
    expires: new Date(Date.now() + 20_000).toISOString(),
  };

  await user.click(checkbox);
  expect(checkbox).toBeChecked();
  act(() => connection.events.Incoming(call));
  expect(screen.getByText("営業への着信")).toBeInTheDocument();

  await user.click(checkbox);
  expect(checkbox).not.toBeChecked();
  expect(screen.queryByText("営業への着信")).toBeNull();
  act(() => connection.events.Incoming(call));
  expect(screen.queryByText("営業への着信")).toBeNull();

  await user.click(checkbox);
  expect(checkbox).toBeChecked();
  act(() => {
    connection.events.Incoming(call);
    connection.events.Incoming(call);
  });
  expect(screen.getAllByText("営業への着信")).toHaveLength(1);
  expect(screen.getAllByRole("button", { name: "応答" })).toHaveLength(1);
  act(() => connection.events.Dismiss(call.id));
  expect(screen.queryByText("営業への着信")).toBeNull();
});
