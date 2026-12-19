import axios from "axios";
import { openAudio, type AudioSession } from "./operator-audio";

type Registration = { provider: "twilio" | "ntt"; token: string };

export class DiagnosticError extends Error {}

async function register(
  { provider, token }: Registration,
  signal: AbortSignal,
) {
  let dispose: (() => void) | undefined;
  let resolve!: () => void;
  let reject!: (reason: Error) => void;
  const result = new Promise<void>((ok, failed) => {
    resolve = ok;
    reject = failed;
  });
  const fail = () =>
    reject(
      new DiagnosticError(
        "回線に接続できません。WebRTC 契約、認証設定、社内ネットワークの WSS 通信を確認してください。",
      ),
    );
  try {
    if (provider === "twilio") {
      const { Device } = await import("@twilio/voice-sdk");
      signal.throwIfAborted();
      const device = new Device(token);
      dispose = () => device.destroy();
      device.on("error", fail);
      device.once("registered", () => resolve());
      signal.addEventListener("abort", fail, { once: true });
      void Promise.resolve(device.register()).catch(fail);
    } else {
      const { createInfobipRtc, InfobipRTCEvent } = await import("infobip-rtc");
      signal.throwIfAborted();
      const rtc = createInfobipRtc(token, {});
      dispose = () => rtc.disconnect();
      rtc.on(InfobipRTCEvent.CONNECTED, () => resolve());
      rtc.on(InfobipRTCEvent.DISCONNECTED, fail);
      signal.addEventListener("abort", fail, { once: true });
      rtc.connect();
    }
    await result;
  } finally {
    signal.removeEventListener("abort", fail);
    dispose?.();
  }
}

export async function diagnose(session: AudioSession, signal: AbortSignal) {
  if (!session.microphoneAvailable)
    throw new DiagnosticError(
      "マイクが切断されています。接続を確認してください。",
    );
  if (typeof RTCPeerConnection === "undefined")
    throw new DiagnosticError(
      "WebRTC が利用できません。最新の Chrome または Edge で開いてください。",
    );
  if (!navigator.onLine)
    throw new DiagnosticError(
      "オフラインです。ネットワークに接続して再試行してください。",
    );
  const controller = new AbortController();
  const cancel = () => controller.abort();
  const timer = setTimeout(cancel, 10000);
  signal.addEventListener("abort", cancel, { once: true });
  try {
    signal.throwIfAborted();
    const { data } = await axios.post<Registration>(
      "/operator/preflight",
      {},
      { signal: controller.signal, headers: { "X-Phone-Admin": "1" } },
    );
    if (!data.token || !["twilio", "ntt"].includes(data.provider))
      throw new Error();
    await register(data, controller.signal);
    if (!session.microphoneAvailable)
      throw new DiagnosticError(
        "マイクが切断されました。接続を確認してください。",
      );
    return data.provider === "twilio" ? "Twilio" : "NTT CPaaS";
  } catch (error) {
    if (controller.signal.aborted)
      throw new DiagnosticError(
        "回線の接続確認がタイムアウトしました。通信環境を確認してください。",
      );
    if (error instanceof DiagnosticError) throw error;
    if (axios.isAxiosError(error) && error.response?.status === 403)
      throw new DiagnosticError(
        "受電部署の登録と WebRTC の有効化を確認してください。",
      );
    throw new DiagnosticError(
      "回線の認証に失敗しました。WebRTC の設定とネットワークを確認してください。",
    );
  } finally {
    clearTimeout(timer);
    signal.removeEventListener("abort", cancel);
  }
}

// 手動診断でのみ、端末内で入力レベルを確認する。静かな場所でも待機は妨げない。
async function microphoneSignal(session: AudioSession, signal: AbortSignal) {
  const samples = new Float32Array(session.input.fftSize);
  for (let i = 0; i < 60; i++) {
    signal.throwIfAborted();
    if (!session.microphoneAvailable)
      throw new DiagnosticError("マイクが切断されました。再接続してください。");
    session.input.getFloatTimeDomainData(samples);
    if (samples.some((value) => Math.abs(value) > 0.01)) return true;
    await new Promise((resolve) => setTimeout(resolve, 50));
  }
  return false;
}

export async function prepareAudio(
  signal: AbortSignal,
  progress: (message: string) => void,
  checkLevel = false,
) {
  progress("マイクを確認中…");
  const session = await openAudio().catch((error: unknown) => {
    if (error instanceof DOMException && error.name === "NotAllowedError")
      throw new DiagnosticError(
        "マイクの使用をブラウザーと OS の設定で許可してください。",
      );
    throw new DiagnosticError(
      "マイクを利用できません。HTTPS で開き、機器の接続と使用許可を確認してください。",
    );
  });
  try {
    signal.throwIfAborted();
    progress("マイク接続済み。回線への登録を確認中…");
    const provider = await diagnose(session, signal);
    signal.throwIfAborted();
    if (checkLevel) {
      progress("マイクに向かって話してください。入力音量を3秒間確認します。");
      const detected = await microphoneSignal(session, signal);
      signal.throwIfAborted();
      progress(
        detected
          ? "マイクの音声入力と " + provider + " への登録を確認しました。"
          : provider +
              " への登録は成功しましたが、マイクの入力音量が小さいか無音です。ミュートと入力機器を確認し、話しながら再診断してください。",
      );
    } else {
      progress("マイクと " + provider + " への登録を確認しました。");
    }
    return session;
  } catch (error) {
    session.close();
    throw error;
  }
}
