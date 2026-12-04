// Voice comms from the server's voice file (FORMAT.md, "Voice file"):
// Opus frames per speaker, decoded with WebCodecs and scheduled on an
// AudioContext at their demo tick.

const HEADER = 12;
const UNKNOWN = 255;

/** @returns {{tick:number, player:number, slot:number, rate:number, frame:Uint8Array}[]} */
export function parseVoice(buffer) {
  const bytes = new Uint8Array(buffer);
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  const magic = String.fromCharCode(...bytes.subarray(0, 4));
  if (bytes.length < HEADER || magic !== "GVOX") throw new Error("not a Garam voice file");
  const count = view.getUint32(8, true);
  const packets = [];
  let at = HEADER;
  for (let i = 0; i < count && at + 10 <= bytes.length; i++) {
    const tick = view.getInt32(at, true);
    const player = bytes[at + 4];
    const slot = bytes[at + 5];
    const rate = view.getUint16(at + 6, true);
    const len = view.getUint16(at + 8, true);
    at += 10;
    packets.push({ tick, player, slot, rate, frame: bytes.subarray(at, at + len) });
    at += len;
  }
  return packets;
}

export async function voiceSupported() {
  if (typeof AudioDecoder === "undefined") return false;
  try {
    const result = await AudioDecoder.isConfigSupported({ codec: "opus", sampleRate: 48000, numberOfChannels: 1 });
    return !!result.supported;
  } catch {
    return false;
  }
}

/** Decodes one speaker's frames in order (Opus decoders are stateful). */
async function decodeStream(frames, rate) {
  const chunks = [];
  const decoder = new AudioDecoder({
    output: (data) => {
      const samples = new Float32Array(data.numberOfFrames);
      data.copyTo(samples, { planeIndex: 0, format: "f32-planar" });
      chunks.push({ samples, rate: data.sampleRate });
      data.close();
    },
    error: () => {},
  });
  decoder.configure({ codec: "opus", sampleRate: rate || 48000, numberOfChannels: 1 });
  const out = [];
  for (const [index, packet] of frames.entries()) {
    try {
      decoder.decode(new EncodedAudioChunk({ type: "key", timestamp: index * 20000, data: packet.frame }));
    } catch {
      // A corrupt frame: skip it, keep the stream going.
    }
  }
  try {
    await decoder.flush();
  } catch {
    // Partial output is still useful.
  }
  decoder.close();
  // decode() outputs in input order; pair them back up with their ticks.
  for (let i = 0; i < chunks.length && i < frames.length; i++) {
    out.push({ tick: frames[i].tick, ...chunks[i] });
  }
  return out;
}

export class VoicePlayer {
  constructor(packets, tickRate = 64) {
    this.packets = packets;
    this.tickRate = tickRate;
    this.ctx = null;
    this.sources = [];
    this.generation = 0;
  }

  /** Speakers (player indexes) with frames between the two ticks. */
  speakers(fromTick, toTick) {
    const set = new Set();
    for (const p of this.packets) if (p.tick >= fromTick && p.tick <= toTick && p.player !== UNKNOWN) set.add(p.player);
    return [...set];
  }

  /**
   * Plays every frame in [fromTick, toTick] (optionally only some players),
   * starting now as if the demo were at `fromTick`.
   */
  async play(fromTick, toTick, players = null) {
    this.stop();
    const generation = ++this.generation;
    if (!this.ctx) this.ctx = new AudioContext();
    if (this.ctx.state === "suspended") await this.ctx.resume();
    const wanted = this.packets.filter(
      (p) => p.tick >= fromTick && p.tick <= toTick && p.player !== UNKNOWN && (!players || players.includes(p.player)),
    );
    const bySpeaker = new Map();
    for (const p of wanted) {
      if (!bySpeaker.has(p.player)) bySpeaker.set(p.player, []);
      bySpeaker.get(p.player).push(p);
    }
    const decoded = await Promise.all([...bySpeaker.values()].map((frames) => decodeStream(frames, frames[0].rate)));
    if (generation !== this.generation) return;
    const start = this.ctx.currentTime + 0.15;
    for (const stream of decoded) {
      let next = 0;
      for (const chunk of stream) {
        const at = Math.max(start + (chunk.tick - fromTick) / this.tickRate, next);
        const buffer = this.ctx.createBuffer(1, chunk.samples.length, chunk.rate);
        buffer.copyToChannel(chunk.samples, 0);
        const source = this.ctx.createBufferSource();
        source.buffer = buffer;
        source.connect(this.ctx.destination);
        source.start(at);
        this.sources.push(source);
        next = at + buffer.duration;
      }
    }
  }

  stop() {
    this.generation++;
    for (const source of this.sources) {
      try {
        source.stop();
      } catch {
        // Already finished.
      }
    }
    this.sources = [];
  }
}
