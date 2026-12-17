import { useEffect, useState } from "react";
import useSWR from "swr";
import type { CallRecord } from "./api/@types";

export function useLiveCalls(load: () => Promise<CallRecord[]>) {
  const { data, error, mutate } = useSWR("live", load);
  const [connection, setConnection] = useState("接続中");
  useEffect(() => {
    type LiveChange = { id: string; call: CallRecord | null };
    let pending: LiveChange[] | undefined;

    function apply(calls: CallRecord[], change: LiveChange) {
      const next = calls.filter((call) => call.id !== change.id);
      return change.call
        ? [change.call, ...next].sort((a, b) =>
            b.started.localeCompare(a.started),
          )
        : next;
    }

    function refresh() {
      const changes: LiveChange[] = [];
      pending = changes;
      void mutate().then(() => {
        if (pending !== changes) return;
        pending = undefined;
        if (changes.length > 0) {
          void mutate((calls) => changes.reduce(apply, calls ?? []), false);
        }
      });
    }

    function applyUpdate(event: MessageEvent<string>) {
      const change = JSON.parse(event.data) as LiveChange;
      if (pending) {
        pending.push(change);
      } else {
        void mutate((calls) => apply(calls ?? [], change), false);
      }
    }
    const events = new EventSource("/api/live/events");
    events.onopen = () => setConnection("接続済み");
    events.onerror = () => setConnection("再接続中");
    events.addEventListener("reset", refresh);
    events.addEventListener("update", applyUpdate);
    return () => {
      pending = undefined;
      events.onopen = null;
      events.onerror = null;
      events.removeEventListener("reset", refresh);
      events.removeEventListener("update", applyUpdate);
      events.close();
    };
  }, [mutate]);

  return { data, error, connection };
}
