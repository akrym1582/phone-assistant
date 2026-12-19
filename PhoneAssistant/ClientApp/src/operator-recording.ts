import { encodeOpus } from "./operator-opus";
import axios from "axios";
import { openDB, type DBSchema } from "idb";

type Part = {
  key: string;
  user: string;
  expires: number;
  bytes: ArrayBuffer;
  checkpointUntil?: number;
  format?: "opus-v1";
};
interface AudioDatabase extends DBSchema {
  audio: { key: string; value: Part };
}
const store = "audio";
const ttl = 600000;
const memory = new Map<string, Part>();
const queues = new Map<string, UploadQueue>();

async function open() {
  return openDB<AudioDatabase>("phone-operator", 1, {
    upgrade(db) {
      db.createObjectStore(store, { keyPath: "key" });
    },
  });
}

// 端末に保存できない間も、開いている画面では再送する。
async function persist(part: Part) {
  const db = await open();
  try {
    await db.put(store, part);
  } finally {
    db.close();
  }
}

async function remove(part: Part) {
  if (memory.get(part.key) === part) memory.delete(part.key);
  const db = await open().catch(() => null);
  if (!db) return;
  try {
    const tx = db.transaction(store, "readwrite");
    const current = await tx.store.get(part.key);
    // 他のタブが退避中の断片を読み出した後に、確定版が保存された場合は消さない。
    if (
      current?.user === part.user &&
      current.expires === part.expires &&
      current.checkpointUntil === part.checkpointUntil
    )
      await tx.store.delete(part.key);
    await tx.done;
  } finally {
    db.close();
  }
}

async function upload(part: Part) {
  const url = part.key + (part.checkpointUntil ? "?checkpoint=1" : "");
  try {
    const response = await axios.post(url, part.bytes, {
      timeout: 10000,
      headers: {
        "Content-Type": "application/octet-stream",
        "X-Phone-Admin": "1",
        ...(part.format ? { "X-Phone-Recording": part.format } : {}),
      },
    });
    // サインイン画面へのリダイレクトは保存成功に含めない。
    if (String(response.headers?.["content-type"]).includes("text/html"))
      return false;
    return true;
  } catch (error) {
    // 先に確定版が届いたときは未完成の退避分だけを破棄する。
    return (
      !!part.checkpointUntil &&
      axios.isAxiosError(error) &&
      error.response?.status === 409
    );
  }
}

class UploadQueue {
  private running = false;
  private requested = false;
  private timer?: ReturnType<typeof setTimeout>;
  private delay = 2000;
  private stopped = false;
  warn?: (text: string) => void;
  constructor(private user: string) {}

  stop() {
    this.stopped = true;
    clearTimeout(this.timer);
    queues.delete(this.user);
  }

  async run(force = false) {
    if (this.stopped) return;
    if (this.running) {
      this.requested = true;
      return;
    }
    if (this.timer && !force && this.delay > 2000) return;
    clearTimeout(this.timer);
    this.timer = undefined;
    this.running = true;
    let retry = false;
    let next = Infinity;
    try {
      do {
        this.requested = false;
        next = Infinity;
        const db = await open().catch(() => null);
        try {
          const keys = new Set([
            ...memory.keys(),
            ...((await db?.getAllKeys(store)) ?? []),
          ]);
          const blocked = new Set<string>();
          // 連番順に送る。音声の再送待ちがあれば、その試行の終了印は後に回す。
          for (const key of [...keys].sort((a, b) =>
            a.localeCompare(b, "en", { numeric: true }),
          )) {
            if (this.stopped) return;
            const part = memory.get(key) ?? (await db?.get(store, key));
            if (!part) continue;
            if (part.expires <= Date.now()) {
              await remove(part);
              if (part.user === this.user)
                this.warn?.(
                  "録音の再送期限が過ぎました。履歴の欠落を確認してください。",
                );
              continue;
            }
            if (
              part.user !== this.user ||
              !/^\/operator\/record\/[\w-]+\/[\w-]+\/\d+(\?missing=1)?$/.test(
                key,
              )
            )
              continue;
            const attempt = key.slice(0, key.lastIndexOf("/"));
            if (blocked.has(attempt)) continue;
            if (part.checkpointUntil && part.checkpointUntil > Date.now()) {
              next = Math.min(next, part.checkpointUntil);
              blocked.add(attempt);
              continue;
            }
            if (this.stopped) return;
            if (!navigator.onLine || !(await upload(part))) {
              blocked.add(attempt);
              retry = true;
              continue;
            }
            await remove(part);
          }
        } finally {
          db?.close();
        }
      } while (this.requested && !retry);
    } catch {
      retry = true;
    } finally {
      this.running = false;
      if (!this.stopped) {
        if (retry) {
          if (this.delay === 2000)
            this.warn?.(
              "未送信の録音があります。通信復旧後に自動で再送します。",
            );
          next = Math.min(next, Date.now() + this.delay);
          this.delay = Math.min(60000, this.delay * 2);
        } else this.delay = 2000;
        if (Number.isFinite(next)) {
          this.timer = setTimeout(
            () => void this.run(true),
            Math.max(0, next - Date.now()),
          );
        }
      }
    }
  }
}
function queue(user: string) {
  let existing = queues.get(user);
  if (!existing) {
    existing = new UploadQueue(user);
    queues.set(user, existing);
  }
  return existing;
}

export function pending(user: string) {
  return queue(user).run(true);
}

export function watchUploads(user: string) {
  const active = queue(user);
  const resume = () => void active.run(true);
  const visible = () => {
    if (document.visibilityState === "visible") resume();
  };
  window.addEventListener("online", resume);
  window.addEventListener("pageshow", resume);
  document.addEventListener("visibilitychange", visible);
  resume();
  return () => {
    window.removeEventListener("online", resume);
    window.removeEventListener("pageshow", resume);
    document.removeEventListener("visibilitychange", visible);
    active.stop();
  };
}

export function recorder(
  user: string,
  call: string,
  attempt: string,
  warn: (text: string) => void,
) {
  let index = 0;
  let writes = Promise.resolve();
  const active = queue(user);
  active.warn = warn;
  let storageWarned = false;
  let failed = false;
  let lastCheckpoint: ArrayBuffer | undefined;

  async function storePart(
    bytes: ArrayBuffer | null,
    missing = false,
    checkpoint = false,
  ) {
    const key =
      "/operator/record/" +
      call +
      "/" +
      attempt +
      "/" +
      index +
      (missing ? "?missing=1" : "");
    if (!checkpoint) index++;
    const part: Part = {
      key,
      user,
      bytes: bytes ?? new ArrayBuffer(0),
      format: bytes ? "opus-v1" : undefined,
      expires: Date.now() + ttl,
      checkpointUntil: checkpoint ? Date.now() + 15000 : undefined,
    };
    try {
      await persist(part);
      memory.delete(key);
    } catch {
      memory.set(key, part);
      if (!storageWarned) {
        storageWarned = true;
        warn(
          "録音を端末に一時保存できません。送信が終わるまで画面を閉じないでください。",
        );
      }
    }
    if (!checkpoint) void active.run();
  }

  return (chunk: ArrayBuffer | null, missing = false, checkpoint = false) => {
    // 圧縮と端末保存だけを直列化し、アップロード完了は待たない。
    writes = writes.then(async () => {
      if (failed) return;
      if (!chunk) return storePart(null, missing);
      let bytes: ArrayBuffer;
      try {
        bytes = await encodeOpus(chunk);
      } catch {
        failed = true;
        warn("録音不可。音声を圧縮できませんでした。通話は続けられます。");
        if (lastCheckpoint) await storePart(lastCheckpoint);
        await storePart(null, true);
        return;
      }
      lastCheckpoint = checkpoint ? bytes : undefined;
      await storePart(bytes, false, checkpoint);
    });
  };
}
