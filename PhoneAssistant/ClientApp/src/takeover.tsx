import { Handoffs } from "./handoffs";
import { connectOperator } from "./operator-wire";
import { useEffect, useRef, useState } from "react";
import axios from "axios";
import useSWR from "swr";
import { prepareAudio, DiagnosticError } from "./operator-preflight";
import type { AudioSession } from "./operator-audio";
import { Button } from "./components/ui/button";

export function Takeover({ id }: { id: string }) {
  return <CallControls key={id} id={id} />;
}

function CallControls({ id }: { id: string }) {
  const path = "/api/live/" + encodeURIComponent(id) + "/takeover";
  const { data, mutate } = useSWR(
    path,
    async (url: string) => (await axios.get<boolean>(url)).data,
    { refreshInterval: 5000, shouldRetryOnError: false },
  );
  const [state, setState] = useState<"idle" | "connecting" | "connected">(
    "idle",
  );
  const [attempt, setAttempt] = useState("");
  const [notice, setNotice] = useState("");
  const [muted, setMuted] = useState(false);
  type Session = {
    abort: AbortController;
    audio?: AudioSession;
    wire?: ReturnType<typeof connectOperator>;
  };
  const sessionRef = useRef<Session | null>(null);
  function release() {
    const current = sessionRef.current;
    sessionRef.current = null;
    current?.abort.abort();
    current?.wire?.close();
    current?.audio?.close();
  }
  useEffect(() => release, []);

  async function take() {
    if (sessionRef.current) return;
    const abort = new AbortController();
    const current: Session = { abort };
    sessionRef.current = current;
    setState("connecting");
    setMuted(false);
    setNotice("");
    function finish(message: string) {
      if (abort.signal.aborted) return;
      release();
      setState("idle");
      setNotice(message);
      void mutate();
    }
    try {
      const audio = await prepareAudio(abort.signal, setNotice);
      if (abort.signal.aborted) {
        audio.close();
        return;
      }
      current.audio = audio;
      audio.onMicrophoneChange(() => {
        if (!audio.microphoneAvailable) finish("マイクが切断されました。");
      });
      const response = await axios.post<{ id: string; ticket: string }>(
        path,
        {},
        {
          headers: { "X-Phone-Admin": "1" },
          signal: abort.signal,
          timeout: 10000,
        },
      );
      if (abort.signal.aborted) return;
      current.wire = connectOperator(
        response.data.id,
        response.data.ticket,
        audio,
        {
          connected() {
            setAttempt(response.data.id);
            setState("connected");
            setNotice("");
          },
          notice: setNotice,
          finished: () => finish("担当者の音声接続が終了しました。"),
        },
      );
    } catch (error) {
      finish(
        error instanceof DiagnosticError
          ? error.message
          : "受話できませんでした。マイク、部署登録、通話の状態を確認してください。",
      );
    }
  }
  if (state === "idle" && !notice && data !== true) return null;
  return (
    <section aria-label="有人介入" className="panel message">
      {state === "idle" && data === true && (
        <Button onClick={() => void take()}>担当者として引き取る</Button>
      )}
      {state === "connecting" && <span>マイクと通話の接続を確認中…</span>}
      {state === "connected" && (
        <>
          <strong>通話中</strong>
          <Button
            variant="outline"
            onClick={() => {
              sessionRef.current?.audio?.setMuted(!muted);
              setMuted(!muted);
            }}
          >
            {muted ? "ミュート解除" : "ミュート"}
          </Button>
          <Button onClick={() => sessionRef.current?.wire?.end()}>終話</Button>
        </>
      )}
      {state === "connected" && <Handoffs key={attempt} attempt={attempt} />}
      {state !== "idle" && (
        <p>別の通話や画面に移動すると音声接続が切れます。</p>
      )}
      {notice && <p role="status">{notice}</p>}
    </section>
  );
}
