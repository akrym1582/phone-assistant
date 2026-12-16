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
    await context.audioWorklet.addModule(workletUrl);
    const node = new AudioWorkletNode(context, "telephone-audio");
    const gain = context.createGain();
    const input = context.createAnalyser();
    const output = context.createAnalyser();
    input.fftSize = output.fftSize = 512;
    let stream = initial;
    let source = context.createMediaStreamSource(stream);
    source.connect(gain);
    gain.connect(input).connect(node);
    node.connect(output).connect(context.destination);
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
      node,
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
        gain.gain.value = muted ? 0 : 1;
      },
      async selectMicrophone(id: string) {
        const replacement = await capture(id);
        if (closed) {
          stop(replacement);
          return;
        }
        try {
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
            await context.setSinkId!(id);
            if (!closed) this.speaker = id;
          }
        : undefined,
      close() {
        closed = true;
        stop(stream);
        source.disconnect();
        node.disconnect();
        void context.close();
      },
    };
  } catch (error) {
    if (initial) stop(initial);
    void context.close();
    throw error;
  }
}

export type AudioSession = Awaited<ReturnType<typeof openAudio>>;
