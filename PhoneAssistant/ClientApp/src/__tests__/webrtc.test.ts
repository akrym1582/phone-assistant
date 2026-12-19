import axios from "axios";
import { afterEach, expect, test, vi } from "vitest";
import { diagnose } from "../operator-preflight";
import type { AudioSession } from "../operator-audio";
import { connectOperator } from "../operator-wire";

const sdk = vi.hoisted(() => ({
  on: new Map<string, (...args: unknown[]) => void>(),
  destroy: vi.fn(),
}));
vi.mock("@twilio/voice-sdk", () => ({
  Device: class {
    on(name: string, fn: () => void) {
      sdk.on.set(name, fn);
    }
    once = this.on;
    register() {
      return sdk.on.get("registered")?.();
    }
    destroy = sdk.destroy;
  },
}));
vi.mock("infobip-rtc", () => ({
  createInfobipRtc: () => ({
    on: (name: string, fn: () => void) => sdk.on.set(name, fn),
    connect: () => sdk.on.get("connected")?.(),
    disconnect: sdk.destroy,
  }),
  InfobipRTCEvent: {
    CONNECTED: "connected",
    DISCONNECTED: "disconnected",
    INCOMING_APPLICATION_CALL: "application",
    INCOMING_WEBRTC_CALL: "webrtc",
  },
  CallsApiEvent: {
    ESTABLISHED: "accept",
    HANGUP: "disconnect",
    ERROR: "error",
  },
}));
afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  sdk.on.clear();
  sdk.destroy.mockClear();
});

test.each(["twilio", "ntt"])(
  "%s の登録後にだけ転送を許可し、終話意思の保存後に切断する",
  async (provider) => {
    const post = vi.spyOn(axios, "post").mockResolvedValue({
      data: {
        provider,
        token: "test",
        user: "user",
        call: "call",
        record: true,
      },
    });
    const events = { connected: vi.fn(), finished: vi.fn(), notice: vi.fn() };
    const session = { bind: vi.fn(), record: vi.fn(), listen: vi.fn() };
    const wire = connectOperator(
      "attempt",
      "ticket",
      session as unknown as AudioSession,
      events,
    );
    await vi.waitFor(() => expect(post).toHaveBeenCalledTimes(2));
    expect(post.mock.calls.map((c) => c[0])).toEqual([
      "/operator/token/attempt",
      "/operator/ready/attempt",
    ]);
    const call = {
      on: (name: string, fn: () => void) => sdk.on.set(name, fn),
      accept: () => sdk.on.get("accept")?.({}),
      getRemoteStream: () => undefined,
      hangup: vi.fn(),
    };
    if (provider === "twilio") sdk.on.get("incoming")?.(call);
    else sdk.on.get("application")?.({ incomingCall: call });
    expect(events.connected).toHaveBeenCalledOnce();
    expect(events.notice).toHaveBeenCalledWith(
      expect.stringContaining("録音不可"),
    );
    expect(session.record).not.toHaveBeenCalled();
    await vi.waitFor(() =>
      expect(post.mock.calls[2]?.[0]).toBe(
        "/operator/record/call/attempt/0?missing=1",
      ),
    );
    post.mockRejectedValueOnce(new Error("offline"));
    await wire.end();
    expect(sdk.destroy).not.toHaveBeenCalled();
    await wire.end();
    expect(post.mock.calls.at(-1)?.[0]).toBe("/operator/hangup/call/attempt");
    expect(sdk.destroy).toHaveBeenCalledOnce();
    expect(events.finished).toHaveBeenCalledOnce();
  },
);

test("録音オフでは保存せず、回線側の切断を正常終話として送らない", async () => {
  const post = vi.spyOn(axios, "post").mockResolvedValue({
    data: {
      provider: "twilio",
      token: "test",
      user: "user",
      call: "call",
      record: false,
    },
  });
  const events = { connected: vi.fn(), finished: vi.fn(), notice: vi.fn() };
  const session = { bind: vi.fn(), record: vi.fn(), listen: vi.fn() };
  connectOperator(
    "attempt",
    "ticket",
    session as unknown as AudioSession,
    events,
  );
  await vi.waitFor(() => expect(post).toHaveBeenCalledTimes(2));
  sdk.on.get("incoming")?.({
    on: (name: string, fn: () => void) => sdk.on.set(name, fn),
    accept: () => sdk.on.get("accept")?.(),
    getRemoteStream: () => ({ getAudioTracks: () => [{ readyState: "live" }] }),
  });
  sdk.on.get("disconnect")?.();
  expect(events.connected).toHaveBeenCalledOnce();
  expect(events.finished).toHaveBeenCalledOnce();
  expect(session.record).not.toHaveBeenCalled();
  expect(post).toHaveBeenCalledTimes(2);
});

test.each(["twilio", "ntt"])(
  "%s 診断は登録後に切断し受電権を使わない",
  async (provider) => {
    vi.stubGlobal("RTCPeerConnection", class {});
    const post = vi
      .spyOn(axios, "post")
      .mockResolvedValue({ data: { provider, token: "probe" } });
    const result = await diagnose(
      { microphoneAvailable: true } as AudioSession,
      new AbortController().signal,
    );
    expect(result).toBe(provider === "twilio" ? "Twilio" : "NTT CPaaS");
    expect(post).toHaveBeenCalledOnce();
    expect(post.mock.calls[0][0]).toBe("/operator/preflight");
    expect(sdk.destroy).toHaveBeenCalledOnce();
    expect(sdk.on.has("incoming")).toBe(false);
  },
);
