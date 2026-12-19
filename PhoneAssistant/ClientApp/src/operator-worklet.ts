// AudioWorkletGlobalScope is not included in the browser's standard type declarations.
declare const sampleRate: number;
declare class AudioWorkletProcessor {
  readonly port: MessagePort;
}
declare function registerProcessor(
  name: string,
  processor: typeof AudioWorkletProcessor,
): void;

class StereoRecorder extends AudioWorkletProcessor {
  private phase = 0;
  private frames = 0;
  private left = 0;
  private right = 0;
  private chunk = new Int16Array(160000);
  private offset = 0;
  private stopped = false;

  constructor() {
    super();
    this.port.onmessage = () => {
      this.stopped = true;
      this.flush();
      this.port.postMessage(null);
    };
  }
  private flush() {
    if (!this.offset) return;
    const bytes = this.chunk.slice(0, this.offset).buffer;
    this.port.postMessage(bytes, [bytes]);
    this.offset = 0;
  }
  process(inputs: Float32Array[][]) {
    if (this.stopped) return false;
    const [caller, operator] = inputs;
    for (let i = 0; i < (caller[0]?.length ?? operator[0]?.length ?? 0); i++) {
      this.left += caller[0]?.[i] ?? 0;
      this.right += operator[0]?.[i] ?? 0;
      this.frames++;
      this.phase += 16000;
      if (this.phase < sampleRate) continue;
      this.phase -= sampleRate;
      for (const value of [this.left, this.right]) {
        this.chunk[this.offset++] = Math.max(
          -32768,
          Math.min(32767, Math.round((value * 32768) / this.frames)),
        );
      }
      this.left = this.right = this.frames = 0;
      if (this.offset === this.chunk.length) this.flush();
      else if (this.offset % 32000 === 0) {
        // 5 秒分の送信前に、現在の断片を 1 秒ごとに端末へ退避する。
        const checkpoint = this.chunk.slice(0, this.offset).buffer;
        this.port.postMessage({ checkpoint }, [checkpoint]);
      }
    }
    return true;
  }
}

registerProcessor("stereo-recorder", StereoRecorder);

export {};
