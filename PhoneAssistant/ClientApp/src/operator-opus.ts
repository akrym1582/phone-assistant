// 発信者と担当者を別々に圧縮し、低ビットレートでも左右の音声を混ぜない。
const config: AudioEncoderConfig = {
  codec: "opus",
  sampleRate: 16000,
  numberOfChannels: 1,
  bitrate: 16000,
  bitrateMode: "constant",
  opus: { format: "opus", frameDuration: 20000 },
};
const frame = 320;
const packet = 40;

export async function supportsOpus() {
  return (
    typeof AudioEncoder !== "undefined" &&
    typeof AudioData !== "undefined" &&
    (await AudioEncoder.isConfigSupported(config)).supported
  );
}

async function channel(
  samples: Int16Array<ArrayBuffer>,
  target: Uint8Array<ArrayBuffer>,
) {
  let offset = 0;
  let failed = false;
  const encoder = new AudioEncoder({
    output(chunk) {
      if (chunk.byteLength !== packet || offset + packet > target.length) {
        failed = true;
        return;
      }
      chunk.copyTo(target.subarray(offset, offset + packet));
      offset += packet;
    },
    error() {
      failed = true;
    },
  });
  try {
    encoder.configure(config);
    const data = new AudioData({
      format: "s16",
      sampleRate: 16000,
      numberOfFrames: samples.length,
      numberOfChannels: 1,
      timestamp: 0,
      data: samples,
    });
    try {
      encoder.encode(data);
    } finally {
      data.close();
    }
    await encoder.flush();
    if (failed || offset !== target.length) throw new Error("Opus packet size");
  } finally {
    if (encoder.state !== "closed") encoder.close();
  }
}

// 各退避分を単独で復元できるように、毎回エンコーダーの遅延を含めて確定する。
export async function encodeOpus(pcm: ArrayBuffer) {
  const count = pcm.byteLength / 4;
  if (!Number.isInteger(count) || count < 1 || count > 80000)
    throw new Error("PCM length");
  const frames = Math.ceil(count / frame);
  const bytes = (frames + 1) * packet;
  const result = new ArrayBuffer(4 + 2 * bytes);
  new DataView(result).setUint32(0, count, true);
  const input = new Int16Array(pcm);
  await Promise.all(
    [0, 1].map((side) => {
      const samples = new Int16Array(frames * frame);
      for (let i = 0; i < count; i++) samples[i] = input[i * 2 + side];
      return channel(samples, new Uint8Array(result, 4 + side * bytes, bytes));
    }),
  );
  return result;
}
