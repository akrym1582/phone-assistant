import axios from "axios";
import type { AudioSession } from "./operator-audio";
import { pending, recorder } from "./operator-recording";

type Events = {
  connected(): void;
  finished(): void;
  notice(text: string): void;
};
type Access = {
  token: string;
  provider: "twilio" | "ntt";
  call: string;
  record: boolean;
  user: string;
};

export function connectOperator(
  attempt: string,
  ticket: string,
  session: AudioSession,
  events: Events,
) {
  const abort = new AbortController();
  const config = {
    signal: abort.signal,
    timeout: 10000,
    headers: { "X-Phone-Admin": "1" },
  };
  let dispose: (() => void) | undefined;
  let release: (() => void) | undefined;
  let stop: (() => void) | undefined;
  let access: Access | undefined;
  let active = false;
  let ending = false;
  const timer = setTimeout(finish, 45000);
  window.addEventListener("pagehide", finish);
  function close() {
    window.removeEventListener("pagehide", finish);
    if (abort.signal.aborted) return;
    abort.abort();
    clearTimeout(timer);
    stop?.();
    release?.();
    session.bind();
    dispose?.();
  }
  function finish() {
    if (abort.signal.aborted) return;
    close();
    events.finished();
  }
  async function connected(remote: MediaStream | undefined, play: boolean) {
    if (abort.signal.aborted || !access || active) return;
    active = true;
    clearTimeout(timer);
    events.connected();
    const save = recorder(access.user, access.call, attempt, events.notice);
    const missing = () => {
      events.notice(
        "録音不可。通話は続けられます。履歴には欠落として記録します。",
      );
      save(null, true);
    };
    const track = remote?.getAudioTracks().find((t) => t.readyState === "live");
    if (!remote || !track) {
      if (access.record) missing();
      return;
    }
    try {
      release = session.listen(remote, play);
    } catch {
      if (access.record) missing();
      if (play) {
        const audio = new Audio();
        audio.srcObject = remote;
        release = () => {
          audio.pause();
          audio.srcObject = null;
        };
        await audio.play();
      }
      return;
    }
    if (!access.record) return;
    let lost = false;
    track.addEventListener("ended", () => {
      if (!abort.signal.aborted) {
        lost = true;
        events.notice("受信音声が途切れました。録音に欠落があります。");
      }
    });
    try {
      if (!session.microphoneAvailable) return missing();
      stop = await session.record((chunk, checkpoint) => {
        if (!session.microphoneAvailable && !abort.signal.aborted) lost = true;
        save(chunk, lost && !chunk, checkpoint);
      });
      if (abort.signal.aborted) stop();
    } catch {
      missing();
    }
  }
  async function start() {
    const { data } = await axios.post<Access>(
      "/operator/token/" + attempt,
      { ticket },
      config,
    );
    access = data;
    void pending(data.user);
    const ready = () =>
      axios
        .post("/operator/ready/" + attempt, { ticket }, config)
        .catch(finish);
    if (data.provider === "twilio") {
      const { Device } = await import("@twilio/voice-sdk");
      if (abort.signal.aborted) return;
      const device = new Device(data.token);
      dispose = () => device.destroy();
      device.on("error", finish);
      device.once("registered", ready);
      device.once("incoming", (call: import("@twilio/voice-sdk").Call) => {
        session.bind({
          mute: (value) => call.mute(value),
          microphone: async (id) => {
            await device.audio?.setInputDevice(id || "default");
          },
          speaker: async (id) => {
            await device.audio?.speakerDevices.set(id || "default");
          },
        });
        call.on(
          "accept",
          () => void connected(call.getRemoteStream(), false).catch(finish),
        );
        call.on("disconnect", finish);
        call.on("cancel", finish);
        call.on("error", finish);
        call.accept();
      });
      if (session.microphone)
        await device.audio?.setInputDevice(session.microphone);
      if (session.speaker)
        await device.audio?.speakerDevices.set(session.speaker);
      await device.register();
    } else {
      const { createInfobipRtc, InfobipRTCEvent, CallsApiEvent } =
        await import("infobip-rtc");
      if (abort.signal.aborted) return;
      const rtc = createInfobipRtc(data.token, {});
      dispose = () => rtc.disconnect();
      let assigned = false;
      function receive(
        call:
          | import("infobip-rtc").IncomingApplicationCall
          | import("infobip-rtc").IncomingWebrtcCall,
      ) {
        if (assigned || abort.signal.aborted) {
          call.decline();
          return;
        }
        assigned = true;
        dispose = () => {
          try {
            call.hangup();
          } finally {
            rtc.disconnect();
          }
        };
        session.bind({
          mute: (value) => void call.mute(value).catch(finish),
          microphone: (id) => call.setAudioInputDevice(id || "default"),
        });
        call.on(CallsApiEvent.ESTABLISHED, ({ stream }) => {
          if (session.microphone)
            void call.setAudioInputDevice(session.microphone).catch(finish);
          void connected(stream, true).catch(finish);
        });
        call.on(CallsApiEvent.HANGUP, finish);
        call.on(CallsApiEvent.ERROR, finish);
        call.accept();
      }
      rtc.on(InfobipRTCEvent.CONNECTED, () => void ready());
      rtc.on(InfobipRTCEvent.DISCONNECTED, finish);
      rtc.on(InfobipRTCEvent.INCOMING_APPLICATION_CALL, (e) =>
        receive(e.incomingCall),
      );
      rtc.on(InfobipRTCEvent.INCOMING_WEBRTC_CALL, (e) =>
        receive(e.incomingCall),
      );
      rtc.connect();
    }
  }
  void start().catch(finish);
  return {
    close,
    async end() {
      if (!access || ending) return;
      ending = true;
      try {
        await axios.post(
          "/operator/hangup/" + access.call + "/" + attempt,
          {},
          config,
        );
        finish();
      } catch {
        ending = false;
        if (!abort.signal.aborted)
          events.notice("終話を確認できません。もう一度操作してください。");
      }
    },
  };
}
