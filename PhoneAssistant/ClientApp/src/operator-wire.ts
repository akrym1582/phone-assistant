import axios from "axios";
import type { AudioSession } from "./operator-audio";

type Events = {
  connected(): void;
  retrying(): void;
  finished(): void;
  muted?(): boolean;
  caption?(text: string): void;
};

// 受電と手動介入で同じ単発チケットの規則を使用する。再接続時に古い音声は再送しない。
export function connectOperator(
  attempt: string,
  ticket: string,
  session: AudioSession,
  events: Events,
) {
  const url = new URL(
    "/operator/audio/" + encodeURIComponent(attempt),
    location.origin,
  );
  url.protocol = location.protocol === "https:" ? "wss:" : "ws:";
  const lifetime = new AbortController();
  let wire: WebSocket | undefined;
  let timer: ReturnType<typeof setTimeout> | undefined;
  let ending = false;
  let retry = 0;

  function pause() {
    clearTimeout(timer);
    session.node.port.onmessage = null;
    session.node.port.postMessage(null);
  }
  function close() {
    if (lifetime.signal.aborted) return;
    lifetime.abort();
    pause();
    const old = wire;
    wire = undefined;
    old?.close();
  }
  function finish() {
    if (lifetime.signal.aborted) return;
    close();
    events.finished();
  }
  function reconnect() {
    const delay = [300, 1000, 4000][retry++];
    if (delay == null || ending) return finish();
    events.retrying();
    timer = setTimeout(async () => {
      try {
        const response = await axios.post<{ ticket: string }>(
          "/operator/reconnect/" + encodeURIComponent(attempt),
          {},
          {
            headers: { "X-Phone-Admin": "1" },
            signal: lifetime.signal,
            timeout: 2500,
          },
        );
        if (lifetime.signal.aborted) return;
        if (!response.data.ticket) return finish();
        open(response.data.ticket);
      } catch (error) {
        if (lifetime.signal.aborted) return;
        if (
          axios.isAxiosError(error) &&
          (!error.response || error.response.status === 409)
        )
          reconnect();
        else finish();
      }
    }, delay);
  }
  function open(token: string) {
    const socket = new WebSocket(url);
    wire = socket;
    socket.binaryType = "arraybuffer";
    let connected = false;
    timer = setTimeout(finish, retry === 0 ? 20000 : 8000);
    socket.onopen = () => {
      if (socket === wire) socket.send(token);
    };
    socket.onmessage = (event: MessageEvent<ArrayBuffer | string>) => {
      if (socket !== wire) return;
      if (typeof event.data === "string") {
        events.caption?.(event.data);
      } else if (
        event.data instanceof ArrayBuffer &&
        event.data.byteLength === 320
      ) {
        if (!connected) {
          connected = true;
          clearTimeout(timer);
          retry = 0;
          events.connected();
        }
        session.node.port.postMessage(event.data, [event.data]);
      }
    };
    session.node.port.onmessage = ({ data }: MessageEvent<ArrayBuffer>) => {
      if (
        socket === wire &&
        socket.readyState === WebSocket.OPEN &&
        socket.bufferedAmount < 1600
      )
        socket.send(events.muted?.() ? new ArrayBuffer(320) : data);
    };
    socket.onclose = (event) => {
      if (socket !== wire) return;
      wire = undefined;
      pause();
      if (!ending && [1006, 1011, 1012, 1013].includes(event?.code))
        reconnect();
      else finish();
    };
  }

  open(ticket);
  return {
    close,
    end() {
      ending = true;
      if (wire?.readyState === WebSocket.OPEN) wire.send("end");
      else finish();
    },
  };
}
