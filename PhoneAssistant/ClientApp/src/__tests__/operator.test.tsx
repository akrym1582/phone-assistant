import "@testing-library/jest-dom/vitest";
import { act, cleanup, render, screen, waitFor } from "@testing-library/react";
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
          return { id: "tenant/user", departments: ["sales"] };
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

test("monitors a connected call while devices change and captions stream", async () => {
  const { stopMicrophone, media, gain, setSinkId, port } = mockAudio();
  connection.invoke.mockImplementationOnce(async () => ({
    id: "tenant/user",
    departments: ["sales"],
  }));
  connection.invoke.mockImplementationOnce(async () => ["sales"]);
  connection.invoke.mockImplementationOnce(async () => "ticket");

  let wire: CallSocket;
  function register(connection: CallSocket) {
    wire = connection;
  }
  class CallSocket {
    static OPEN = 1;
    readyState = CallSocket.OPEN;
    bufferedAmount = 0;
    onmessage?: (event: { data: string | ArrayBuffer }) => void;
    onclose?: () => void;
    send = vi.fn();
    close = vi.fn();
    constructor() {
      register(this);
    }
  }
  vi.stubGlobal("WebSocket", CallSocket);
  const user = userEvent.setup();
  render(<OperatorPage />);
  await screen.findByText("tenant/user");
  await user.click(screen.getByRole("checkbox", { name: "受電待機中" }));
  act(() =>
    connection.events.Incoming({
      id: "attempt",
      department: "営業",
      purpose: "見積もり",
    }),
  );
  await user.click(screen.getByRole("button", { name: "応答" }));
  act(() => wire.onmessage?.({ data: new ArrayBuffer(320) }));
  expect(screen.getByText("入力波形")).toBeInTheDocument();
  expect(screen.getByText("出力波形")).toBeInTheDocument();

  const mic = screen.getByRole("combobox", { name: "マイク" });
  const output = screen.getByRole("combobox", { name: "音声出力先" });
  await user.selectOptions(
    mic,
    await screen.findByRole("option", { name: "USB マイク" }),
  );
  await waitFor(() => expect(mic).toHaveValue("headset-mic"));
  expect(media.getUserMedia).toHaveBeenLastCalledWith({
    audio: {
      deviceId: { exact: "headset-mic" },
      echoCancellation: true,
      channelCount: 1,
    },
  });
  expect(stopMicrophone).toHaveBeenCalledOnce();
  await user.selectOptions(output, "headset-out");
  await waitFor(() => expect(output).toHaveValue("headset-out"));
  expect(setSinkId).toHaveBeenLastCalledWith("headset-out");

  await user.click(screen.getByRole("button", { name: "ミュート" }));
  expect(gain.value).toBe(0);
  const captured = new Uint8Array(320).fill(42).buffer;
  port.onmessage?.({ data: captured });
  expect(wire!.send).toHaveBeenLastCalledWith(new ArrayBuffer(320));

  media.getUserMedia.mockRejectedValueOnce(new Error("permission denied"));
  await user.selectOptions(mic, "");
  expect(
    await screen.findByText("マイクを切り替えられませんでした。"),
  ).toBeInTheDocument();
  expect(mic).toHaveValue("headset-mic");
  expect(stopMicrophone).toHaveBeenCalledOnce();

  media.enumerateDevices.mockResolvedValue([]);
  act(() => media.dispatchEvent(new Event("devicechange")));
  await waitFor(() => expect(output).toHaveValue(""));
  expect(mic).toHaveValue("");
  expect(setSinkId).toHaveBeenLastCalledWith("");
  expect(gain.value).toBe(0);
  expect(wire!.close).not.toHaveBeenCalled();

  function receive(payload: object) {
    act(() => wire.onmessage?.({ data: JSON.stringify(payload) }));
  }
  receive({ type: "captionStatus", status: "ready" });
  receive({
    type: "caption",
    speaker: "caller",
    text: "見積もりを",
    final: false,
  });
  receive({
    type: "caption",
    speaker: "operator",
    text: "承知しました。",
    final: true,
  });
  expect(screen.getByText("見積もりを")).toBeInTheDocument();
  expect(screen.getByRole("log")).toHaveTextContent("担当者 承知しました。");
  receive({
    type: "caption",
    speaker: "caller",
    text: "見積もりをお願いします。",
    final: true,
  });
  expect(screen.queryByText("見積もりを")).not.toBeInTheDocument();
  expect(screen.getByRole("log")).toHaveTextContent(
    "発信者 見積もりをお願いします。",
  );
  receive({ type: "captionStatus", status: "error" });
  expect(
    screen.getByText("ライブ字幕を利用できません。通話は続けられます。"),
  ).toBeInTheDocument();
  expect(screen.getByRole("heading", { name: "通話中" })).toBeInTheDocument();
  await user.click(screen.getByRole("button", { name: "終話" }));
  expect(wire!.send).toHaveBeenLastCalledWith("end");
  act(() => wire.onclose?.());
  expect(
    screen.queryByRole("region", { name: "通話の字幕" }),
  ).not.toBeInTheDocument();
  expect(port.onmessage).toBeNull();
  expect(gain.value).toBe(1);
});
