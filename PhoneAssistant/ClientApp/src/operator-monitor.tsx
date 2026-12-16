import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { Button } from "./components/ui/button";
import type { AudioSession } from "./operator-audio";

type Speaker = "caller" | "operator";
type Caption = {
  type: "caption";
  speaker: Speaker;
  text: string;
  final: boolean;
};
type CaptionStatus =
  "connecting" | "ready" | "unrecorded" | "unconfigured" | "error";

export type Captions = {
  status: CaptionStatus;
  partial: Partial<Record<Speaker, string>>;
  lines: (Caption & { id: number })[];
};

export const emptyCaptions: Captions = {
  status: "connecting",
  partial: {},
  lines: [],
};

const statusText: Record<CaptionStatus, string> = {
  connecting: "字幕に接続しています。",
  ready: "発話を認識するまでお待ちください。",
  unrecorded: "録音が無効な通話のため、字幕は表示されません。",
  unconfigured: "ライブ字幕は設定されていません。",
  error: "ライブ字幕を利用できません。通話は続けられます。",
};

export function updateCaptions(state: Captions, payload: unknown): Captions {
  if (!payload || typeof payload !== "object") return state;
  const event = payload as Record<string, unknown>;
  if (
    event.type === "captionStatus" &&
    typeof event.status === "string" &&
    Object.hasOwn(statusText, event.status)
  ) {
    return { ...state, status: event.status as CaptionStatus, partial: {} };
  }
  if (
    state.status !== "ready" ||
    event.type !== "caption" ||
    (event.speaker !== "caller" && event.speaker !== "operator") ||
    typeof event.text !== "string" ||
    typeof event.final !== "boolean"
  )
    return state;

  const { speaker, text, final } = event;
  const partial = { ...state.partial, [speaker]: final ? "" : text };
  if (!final || !text) return { ...state, partial };
  const id = (state.lines.at(-1)?.id ?? 0) + 1;
  return {
    ...state,
    partial,
    lines: [
      ...state.lines.slice(-499),
      { type: "caption", speaker, text, final, id },
    ],
  };
}

function Waveform({
  label,
  analyser,
}: {
  label: string;
  analyser: AnalyserNode;
}) {
  const canvasRef = useRef<HTMLCanvasElement>(null);
  useEffect(() => {
    const element = canvasRef.current;
    const context = element?.getContext("2d");
    if (!element || !context) return;
    const samples = new Float32Array(analyser.fftSize);
    let nextFrame: number;
    function draw() {
      if (!context || !element) return;
      analyser.getFloatTimeDomainData(samples);
      const { width, height } = element;
      context.clearRect(0, 0, width, height);
      context.beginPath();
      samples.forEach((sample, i) => {
        const x = (i * width) / (samples.length - 1);
        const y = (height / 2) * (1 - Math.max(-1, Math.min(1, sample)));
        if (i === 0) context.moveTo(x, y);
        else context.lineTo(x, y);
      });
      context.strokeStyle = "#1d4ed8";
      context.lineWidth = 2;
      context.stroke();
      nextFrame = requestAnimationFrame(draw);
    }
    nextFrame = requestAnimationFrame(draw);
    return () => cancelAnimationFrame(nextFrame);
  }, [analyser]);

  return (
    <figure className="operator-wave">
      <figcaption>{label}</figcaption>
      <canvas ref={canvasRef} width={640} height={104} aria-hidden="true" />
    </figure>
  );
}

function AudioDevices({ session }: { session: AudioSession }) {
  const [devices, setDevices] = useState<MediaDeviceInfo[]>([]);
  const [selected, setSelected] = useState({
    microphone: session.microphone,
    speaker: session.speaker,
  });
  const [changing, setChanging] = useState(false);
  const [message, setMessage] = useState("");
  const busyRef = useRef(false);
  const mountedRef = useRef(false);
  const refreshRef = useRef<(() => void) | null>(null);
  const refreshPendingRef = useRef(false);

  useEffect(() => {
    mountedRef.current = true;
    const media = navigator.mediaDevices;
    async function refresh() {
      if (busyRef.current) {
        refreshPendingRef.current = true;
        return;
      }
      busyRef.current = true;
      try {
        const list = await media.enumerateDevices();
        if (!mountedRef.current) return;
        setDevices(list);
        const restoreInput =
          !session.microphoneAvailable ||
          (session.microphone &&
            !list.some(
              (device) =>
                device.kind === "audioinput" &&
                device.deviceId === session.microphone,
            ));
        const restoreOutput =
          session.speaker &&
          !list.some(
            (device) =>
              device.kind === "audiooutput" &&
              device.deviceId === session.speaker,
          );
        if (restoreInput || restoreOutput) {
          setChanging(true);
          const results = await Promise.allSettled([
            restoreInput ? session.selectMicrophone("") : undefined,
            restoreOutput ? session.selectSpeaker?.("") : undefined,
          ]);
          if (mountedRef.current) {
            setMessage(
              results.some((result) => result.status === "rejected")
                ? "システム既定の音声機器に切り替えられません。接続を確認してください。"
                : "",
            );
          }
        }
      } catch {
        if (mountedRef.current)
          setMessage("音声機器を確認できません。接続を確認してください。");
      } finally {
        busyRef.current = false;
        if (mountedRef.current) {
          setSelected({
            microphone: session.microphone,
            speaker: session.speaker,
          });
          setChanging(false);
          if (refreshPendingRef.current) {
            refreshPendingRef.current = false;
            void refresh();
          }
        }
      }
    }
    const onDeviceChange = () => void refresh();
    refreshRef.current = onDeviceChange;
    const unsubscribe = session.onMicrophoneChange(onDeviceChange);
    media.addEventListener("devicechange", onDeviceChange);
    void refresh();
    return () => {
      mountedRef.current = false;
      refreshRef.current = null;
      refreshPendingRef.current = false;
      unsubscribe();
      media.removeEventListener("devicechange", onDeviceChange);
    };
  }, [session]);

  async function change(kind: "microphone" | "speaker", id: string) {
    if (busyRef.current) return;
    busyRef.current = true;
    setChanging(true);
    setMessage("");
    try {
      if (kind === "microphone") await session.selectMicrophone(id);
      else await session.selectSpeaker?.(id);
    } catch {
      if (mountedRef.current)
        setMessage(
          kind === "microphone"
            ? "マイクを切り替えられませんでした。"
            : "音声出力先を切り替えられませんでした。",
        );
    } finally {
      busyRef.current = false;
      if (mountedRef.current) {
        setSelected({
          microphone: session.microphone,
          speaker: session.speaker,
        });
        setChanging(false);
        if (refreshPendingRef.current) {
          refreshPendingRef.current = false;
          refreshRef.current?.();
        }
      }
    }
  }

  function options(kind: MediaDeviceKind, value: string) {
    const list = devices.filter(
      (device) =>
        device.kind === kind &&
        device.deviceId &&
        device.deviceId !== "default",
    );
    return (
      <>
        <option value="">システム既定</option>
        {value && !list.some((device) => device.deviceId === value) && (
          <option value={value}>選択中の機器</option>
        )}
        {list.map((device, i) => (
          <option key={device.deviceId} value={device.deviceId}>
            {device.label ||
              (kind === "audioinput" ? "マイク" : "出力先") + " " + (i + 1)}
          </option>
        ))}
      </>
    );
  }

  return (
    <>
      <div className="operator-devices">
        <label>
          マイク
          <select
            value={selected.microphone}
            disabled={changing}
            onChange={(event) => void change("microphone", event.target.value)}
          >
            {options("audioinput", selected.microphone)}
          </select>
        </label>
        <label>
          音声出力先
          <select
            value={selected.speaker}
            disabled={changing || !session.selectSpeaker}
            onChange={(event) => void change("speaker", event.target.value)}
          >
            {options("audiooutput", selected.speaker)}
          </select>
        </label>
      </div>
      {!session.selectSpeaker && (
        <p>このブラウザーではシステム既定の出力先を使います。</p>
      )}
      {message && <p role="status">{message}</p>}
    </>
  );
}

const names: Record<Speaker, string> = { caller: "発信者", operator: "担当者" };

export function OperatorMonitor({
  session,
  captions,
}: {
  session: AudioSession;
  captions: Captions;
}) {
  const transcriptRef = useRef<HTMLDivElement>(null);
  const [following, setFollowing] = useState(true);
  useLayoutEffect(() => {
    const element = transcriptRef.current;
    if (element && following) element.scrollTop = element.scrollHeight;
  }, [captions, following]);

  return (
    <div className="operator-monitor">
      <AudioDevices session={session} />
      <div className="operator-waves">
        <Waveform label="入力波形" analyser={session.input} />
        <Waveform label="出力波形" analyser={session.output} />
      </div>
      <section aria-labelledby="operator-caption-title">
        <div className="operator-caption-header">
          <h3 id="operator-caption-title">リアルタイム字幕</h3>
          {!following && (
            <Button
              type="button"
              variant="ghost"
              onClick={() => setFollowing(true)}
            >
              最新の字幕へ
            </Button>
          )}
        </div>
        <div
          className="operator-captions"
          role="region"
          aria-label="通話の字幕"
          tabIndex={0}
          ref={transcriptRef}
          onScroll={(event) => {
            const { scrollHeight, scrollTop, clientHeight } =
              event.currentTarget;
            setFollowing(scrollHeight - scrollTop - clientHeight < 20);
          }}
        >
          {(captions.status !== "ready" ||
            (!captions.lines.length &&
              !Object.values(captions.partial).some(Boolean))) && (
            <p role="status">{statusText[captions.status]}</p>
          )}
          <div role="log" aria-label="確定した字幕" aria-relevant="additions">
            {captions.lines.map((line) => (
              <p key={line.id}>
                <strong>{names[line.speaker]}</strong> {line.text}
              </p>
            ))}
          </div>
          {(["caller", "operator"] as const).map(
            (speaker) =>
              captions.partial[speaker] && (
                <p key={speaker} className="operator-partial">
                  <strong>{names[speaker]}</strong> {captions.partial[speaker]}
                </p>
              ),
          )}
        </div>
      </section>
    </div>
  );
}
