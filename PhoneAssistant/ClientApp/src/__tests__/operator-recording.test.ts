import "fake-indexeddb/auto";
import { deleteDB, openDB } from "idb";
import axios from "axios";
import { afterEach, expect, test, vi } from "vitest";
import { watchUploads, recorder } from "../operator-recording";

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
  ).toEqual([320000, 320000, 4000, 0]);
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
