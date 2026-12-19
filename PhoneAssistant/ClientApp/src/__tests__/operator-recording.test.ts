import "fake-indexeddb/auto";
import { deleteDB, openDB } from "idb";
import axios from "axios";
import { afterEach, expect, test, vi } from "vitest";
import { watchUploads, recorder } from "../operator-recording";

import { encodeOpus, supportsOpus } from "../operator-opus";

function mockCodecs() {
  const configure = vi.fn();
  vi.stubGlobal(
    "AudioData",
    class {
      constructor(readonly init: { data: Int16Array }) {}
      close() {}
    },
  );
  vi.stubGlobal(
    "AudioEncoder",
    class {
      static isConfigSupported = async () => ({ supported: true });
      constructor(readonly callbacks: { output: (chunk: unknown) => void }) {}
      configure = configure;
      encode(input: { init: { data: Int16Array } }) {
        const samples = input.init.data;
        for (let i = 0; i <= samples.length / 320; i++) {
          this.callbacks.output({
            byteLength: 40,
            copyTo: (dest: Uint8Array) => dest.fill(samples[0]),
          });
        }
      }
      flush() {}
      close() {}
    },
  );
  return configure;
}

const name = "phone-operator";
const base = "/operator/record/call/attempt/";
let stop: (() => void) | undefined;
afterEach(async () => {
  stop?.();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  await deleteDB(name);
});
async function keys() {
  const db = await openDB(name);
  try {
    return await db.getAllKeys("audio");
  } finally {
    db.close();
  }
}
test("通信復旧後は先頭から順に再送し最後に終了印を届ける", async () => {
  const post = vi
    .spyOn(axios, "post")
    .mockResolvedValue({ headers: {} })
    .mockRejectedValueOnce(new Error());
  const warn = vi.fn();
  stop = watchUploads("alice");
  mockCodecs();
  const save = recorder("alice", "call", "attempt", warn);
  save(new ArrayBuffer(64000), false, true);
  save(new ArrayBuffer(320000));
  save(new ArrayBuffer(4000));
  save(null);
  await vi.waitFor(async () => {
    expect(warn).toHaveBeenCalled();
    expect(await keys()).toHaveLength(3);
  });
  expect(post).toHaveBeenCalledTimes(1);
  window.dispatchEvent(new Event("online"));
  await vi.waitFor(async () => expect(await keys()).toHaveLength(0));
  expect(post.mock.calls.map(([url]) => url)).toEqual(
    [0, 0, 1, 2].map((i) => base + i),
  );
  expect(
    post.mock.calls.map(([, bytes]) => (bytes as ArrayBuffer).byteLength),
  ).toEqual([20084, 20084, 404, 0]);
  expect(
    post.mock.calls.map(
      ([, , config]) => config?.headers?.["X-Phone-Recording"],
    ),
  ).toEqual(["opus-v1", "opus-v1", "opus-v1", undefined]);
});
test("再起動後は本人の退避分だけを回収し、終話前なら保持する", async () => {
  const db = await openDB(name, 1, {
    upgrade(db) {
      db.createObjectStore("audio", { keyPath: "key" });
    },
  });
  const part = {
    user: "alice",
    expires: Date.now() + 60000,
    bytes: new ArrayBuffer(64000),
  };
  await db.put("audio", {
    ...part,
    key: base + 0,
    checkpointUntil: Date.now() - 1,
  });
  await db.put("audio", { ...part, key: base + 1, user: "bob" });
  await db.put("audio", { ...part, key: base + 2, expires: Date.now() - 1 });
  db.close();
  const post = vi
    .spyOn(axios, "post")
    .mockRejectedValueOnce({ isAxiosError: true, response: { status: 425 } })
    .mockResolvedValue({ headers: {} });
  stop = watchUploads("alice");
  await vi.waitFor(async () =>
    expect(await keys()).toEqual([base + 0, base + 1]),
  );
  window.dispatchEvent(new Event("pageshow"));
  await vi.waitFor(async () => expect(await keys()).toEqual([base + 1]));
  expect(post.mock.calls.map(([url]) => url)).toEqual(
    Array(2).fill(base + "0?checkpoint=1"),
  );
  expect(post.mock.calls[0][2]?.headers?.["X-Phone-Recording"]).toBeUndefined();
});
test("認証画面への転送を成功とみなさず時間経過でも再送する", async () => {
  const post = vi
    .spyOn(axios, "post")
    .mockResolvedValueOnce({ headers: { "content-type": "text/html" } })
    .mockResolvedValue({ headers: {} });
  stop = watchUploads("alice");
  recorder("alice", "call", "attempt", vi.fn())(null, true);
  await vi.waitFor(() => expect(post).toHaveBeenCalledTimes(2), {
    timeout: 4000,
  });
  expect(post.mock.calls[1][0]).toBe(base + "0?missing=1");
  await vi.waitFor(async () => expect(await keys()).toHaveLength(0));
});

test("1 秒ごとの退避は同じ断片を更新し、5 秒分の確定後に次の断片へ進む", async () => {
  const messages: ({ checkpoint: ArrayBuffer } | ArrayBuffer | null)[] = [];
  const port = {
    postMessage: (data: (typeof messages)[number]) => messages.push(data),
    onmessage: () => {},
  };
  vi.stubGlobal("sampleRate", 48000);
  vi.stubGlobal(
    "AudioWorkletProcessor",
    class {
      port = port;
    },
  );
  let worklet!: { process(inputs: Float32Array[][]): boolean };
  vi.stubGlobal(
    "registerProcessor",
    (_name: string, processor: new () => typeof worklet) => {
      worklet = new processor();
    },
  );
  await import("../operator-worklet");
  const channel = new Float32Array(48000);
  for (let i = 0; i < 6; i++) worklet.process([[channel], [channel]]);
  port.onmessage();
  expect(
    messages.map((data) =>
      data && "checkpoint" in data
        ? -data.checkpoint.byteLength
        : data?.byteLength,
    ),
  ).toEqual([
    -64000,
    -128000,
    -192000,
    -256000,
    320000,
    -64000,
    64000,
    undefined,
  ]);
});

test("IndexedDB が使用できなくても警告して画面内で再送する", async () => {
  mockCodecs();
  vi.stubGlobal("indexedDB", undefined);
  const post = vi
    .spyOn(axios, "post")
    .mockRejectedValueOnce(new Error())
    .mockResolvedValue({ headers: {} });
  const warn = vi.fn();
  stop = watchUploads("alice");
  recorder("alice", "call", "attempt", warn)(new ArrayBuffer(4000));
  await vi.waitFor(() => expect(warn).toHaveBeenCalledTimes(2));
  expect(warn).toHaveBeenCalledWith(
    expect.stringContaining("一時保存できません"),
  );
  window.dispatchEvent(new Event("online"));
  await vi.waitFor(() => expect(post).toHaveBeenCalledTimes(2));
});

test("左右を各16kbpsの独立したOpusにして短い終話断片の実長を残す", async () => {
  const configure = mockCodecs();
  expect(await supportsOpus()).toBe(true);
  const result = await encodeOpus(new Int16Array([5, 9, 1, 2]).buffer);
  expect(configure).toHaveBeenCalledTimes(2);
  expect(configure).toHaveBeenCalledWith(
    expect.objectContaining({
      codec: "opus",
      bitrateMode: "constant",
      bitrate: 16000,
      numberOfChannels: 1,
      sampleRate: 16000,
    }),
  );
  expect(new DataView(result).getUint32(0, true)).toBe(2);
  expect(result.byteLength).toBe(164);
  expect(new Uint8Array(result, 4, 80).every((x) => x === 5)).toBe(true);
  expect(new Uint8Array(result, 84).every((x) => x === 9)).toBe(true);
});

test("圧縮失敗は直近の退避分を確定してから欠落を通知する", async () => {
  mockCodecs();
  const warn = vi.fn();
  const post = vi.spyOn(axios, "post").mockResolvedValue({ headers: {} });
  stop = watchUploads("alice");
  const save = recorder("alice", "call", "attempt", warn);
  save(new ArrayBuffer(64000), false, true);
  save(new ArrayBuffer(3));
  save(null);
  await vi.waitFor(() => expect(post).toHaveBeenCalledTimes(2));
  expect(post.mock.calls.map(([url]) => url)).toEqual([
    base + "0",
    base + "1?missing=1",
  ]);
  expect((post.mock.calls[0][1] as ArrayBuffer).byteLength).toBe(4084);
  expect(warn).toHaveBeenCalledWith(expect.stringContaining("録音不可"));
  await vi.waitFor(async () => expect(await keys()).toHaveLength(0));
});
