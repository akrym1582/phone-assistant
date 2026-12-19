import { useEffect, useRef, useState } from "react";
import type { AudioSession } from "./operator-audio";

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

export function OperatorMonitor({ session }: { session: AudioSession }) {
  return (
    <div className="operator-monitor">
      <AudioDevices session={session} />
      <div className="operator-waves">
        <Waveform label="入力波形" analyser={session.input} />
        <Waveform label="出力波形" analyser={session.output} />
      </div>
    </div>
  );
}
