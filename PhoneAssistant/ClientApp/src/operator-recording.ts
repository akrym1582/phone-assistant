import axios from "axios";

type Part = { key: string; user: string; expires: number; bytes: ArrayBuffer };
const store = "audio";
async function transaction<T>(
  action: (table: IDBObjectStore) => IDBRequest<T>,
) {
  return new Promise<T>((resolve, reject) => {
    const request = indexedDB.open("phone-operator", 1);
    request.onupgradeneeded = () =>
      request.result.createObjectStore(store, { keyPath: "key" });
    request.onerror = () => reject(request.error);
    request.onsuccess = () => {
      const db = request.result;
      const tx = db.transaction(store, "readwrite");
      const result = action(tx.objectStore(store));
      tx.oncomplete = () => resolve(result.result);
      tx.onabort = () => reject(tx.error);
      db.close();
    };
  });
}
async function send(part: Part) {
  if (part.expires > Date.now()) {
    await axios.post(part.key, part.bytes, {
      timeout: 10000,
      headers: {
        "Content-Type": "application/octet-stream",
        "X-Phone-Admin": "1",
      },
    });
  }
  await transaction((table) => table.delete(part.key)).catch(() => undefined);
}
export async function pending(user: string) {
  const list: Part[] = await transaction((table) => table.getAll()).catch(
    () => [],
  );
  for (const part of list) {
    if (part.expires <= Date.now() || part.user === user)
      await send(part).catch(() => undefined);
  }
}
export function recorder(
  user: string,
  call: string,
  attempt: string,
  warn: (text: string) => void,
) {
  let index = 0;
  let chain = Promise.resolve();
  return (chunk: ArrayBuffer | null, missing = false) => {
    const key =
      "/operator/record/" +
      call +
      "/" +
      attempt +
      "/" +
      index++ +
      (missing ? "?missing=1" : "");
    const part: Part = {
      key,
      user,
      bytes: chunk ?? new ArrayBuffer(0),
      expires: Date.now() + 600000,
    };
    const saved = transaction((table) => table.put(part)).catch(
      () => undefined,
    );
    chain = chain.then(async () => {
      await saved;
      try {
        await send(part);
      } catch {
        setTimeout(() => void pending(user), 15000);
        warn("録音の送信に失敗しました。履歴に欠落が生じる場合があります。");
      }
    });
  };
}
