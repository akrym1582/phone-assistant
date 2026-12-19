import { supportsOpus } from "./operator-opus";
import workletUrl from "./operator-worklet?worker&url";

async function capture(deviceId = "") {
  return navigator.mediaDevices.getUserMedia({
    audio: {
      ...(deviceId && { deviceId: { exact: deviceId } }),
      echoCancellation: true,
      channelCount: 1,
    },
  });
}

function stop(stream: MediaStream) {
  stream.getTracks().forEach((track) => track.stop());
}

export async function openAudio() {
  const context = new AudioContext() as AudioContext & {
    setSinkId?: (id: string) => Promise<void>;
  };
  let initial: MediaStream | undefined;
  try {
    await context.resume();
    initial = await capture();
    let controls:
      | {
          mute(value: boolean): void;
          microphone(id: string): Promise<void>;
          speaker?(id: string): Promise<void>;
        }
      | undefined;
    const gain = context.createGain();
    const input = context.createAnalyser();
    const output = context.createAnalyser();
    input.fftSize = output.fftSize = 512;
    let stream = initial;
    let source = context.createMediaStreamSource(stream);
    source.connect(gain);
    gain.connect(input);
    let closed = false;
    let onMicrophoneEnded: (() => void) | undefined;
    function watchMicrophone() {
      stream.getAudioTracks().forEach((track) => {
        track.onended = () => {
          if (!closed) onMicrophoneEnded?.();
        };
      });
    }
    watchMicrophone();
    return {
      bind(value?: typeof controls) {
        controls = value;
      },
      listen(remote: MediaStream, play: boolean) {
        const incoming = context.createMediaStreamSource(remote);
        incoming.connect(output);
        if (play) incoming.connect(context.destination);
        return () => incoming.disconnect();
      },
      async record(
        onData: (chunk: ArrayBuffer | null, checkpoint?: boolean) => void,
      ) {
        if (!(await supportsOpus())) throw new Error("Opus unavailable");
        await context.audioWorklet.addModule(workletUrl);
        const node = new AudioWorkletNode(context, "stereo-recorder", {
          numberOfInputs: 2,
          channelCount: 1,
          channelCountMode: "explicit",
        });
        output.connect(node, 0, 0);
        input.connect(node, 0, 1);
        node.connect(context.destination);
        node.port.onmessage = ({
          data,
        }: MessageEvent<ArrayBuffer | null | { checkpoint: ArrayBuffer }>) => {
          if (data && "checkpoint" in data) {
            onData(data.checkpoint, true);
            return;
          }
          if (data === null) {
            input.disconnect(node);
            output.disconnect(node);
            node.disconnect();
          }
          onData(data);
        };
        return () => node.port.postMessage(null);
      },
      input,
      output,
      microphone: "",
      speaker: "",
      onMicrophoneChange(listener: () => void) {
        onMicrophoneEnded = listener;
        return () => {
          onMicrophoneEnded = undefined;
        };
      },
      get microphoneAvailable() {
        return stream
          .getAudioTracks()
          .some((track) => track.readyState === "live");
      },
      setMuted(muted: boolean) {
        controls?.mute(muted);
        gain.gain.value = muted ? 0 : 1;
      },
      async selectMicrophone(id: string) {
        const replacement = await capture(id);
        if (closed) {
          stop(replacement);
          return;
        }
        try {
          await controls?.microphone(id);
          const next = context.createMediaStreamSource(replacement);
          next.connect(gain);
          source.disconnect();
          stop(stream);
          source = next;
          stream = replacement;
          this.microphone = id;
          watchMicrophone();
        } catch (error) {
          stop(replacement);
          throw error;
        }
      },
      selectSpeaker: context.setSinkId
        ? async function (this: { speaker: string }, id: string) {
            await controls?.speaker?.(id);
            await context.setSinkId!(id);
            if (!closed) this.speaker = id;
          }
        : undefined,
      close() {
        closed = true;
        stop(stream);
        source.disconnect();
        setTimeout(() => void context.close(), 500);
      },
    };
  } catch (error) {
    if (initial) stop(initial);
    void context.close();
    throw error;
  }
}

export type AudioSession = Awaited<ReturnType<typeof openAudio>>;
