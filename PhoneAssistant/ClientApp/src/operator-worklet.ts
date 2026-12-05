// AudioWorkletGlobalScope is not included in the browser's standard type declarations.
declare const sampleRate: number;
declare class AudioWorkletProcessor {
  readonly port: MessagePort;
}
declare function registerProcessor(
  name: string,
  processor: typeof AudioWorkletProcessor,
): void;

class TelephoneAudio extends AudioWorkletProcessor {
  private phase = 0;
  private sum = 0;
  private count = 0;
  private capture = new Int16Array(160);
  private offset = 0;
  private playback: Int16Array[] = [];
  private sample = 0;
  private playPhase = 0;

  constructor() {
    super();
    this.port.onmessage = ({ data }: MessageEvent<ArrayBuffer | null>) => {
      if (data === null) {
        this.playback = [];
        this.sample = 0;
        return;
      }
      if (this.playback.length >= 5) {
        this.playback.shift();
        this.sample = 0;
      }
      this.playback.push(new Int16Array(data));
    };
  }

  process(inputs: Float32Array[][], outputs: Float32Array[][]) {
    const mic = inputs[0]?.[0];
    const speaker = outputs[0]?.[0];
    if (!speaker) return true;

    for (let i = 0; i < speaker.length; i++) {
      this.sum += mic?.[i] ?? 0;
      this.count++;
      this.phase += 8000;
      if (this.phase >= sampleRate) {
        this.phase -= sampleRate;
        const sample = Math.max(-1, Math.min(1, this.sum / this.count));
        this.capture[this.offset++] = sample * 32767;
        this.sum = 0;
        this.count = 0;
        if (this.offset === 160) {
          this.port.postMessage(this.capture.buffer, [this.capture.buffer]);
          this.capture = new Int16Array(160);
          this.offset = 0;
        }
      }

      const frame = this.playback[0];
      if (frame) {
        speaker[i] = frame[this.sample] / 32768;
        this.playPhase += 8000;
        if (this.playPhase >= sampleRate) {
          this.playPhase -= sampleRate;
          if (++this.sample === frame.length) {
            this.playback.shift();
            this.sample = 0;
          }
        }
      }
    }
    return true;
  }
}

registerProcessor("telephone-audio", TelephoneAudio);
