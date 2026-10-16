// Original score for the "cold-white instrument" cut.
//
// Everything here is synthesized from first principles: no library music, no
// samples, no borrowed melody. The piece is a pure function of the sample
// index, so it is byte-identical on every run.
//
// Voice (deliberately unlike a trailer bed):
//   · two-note alternating sub bass, A1 / F1, half notes at 84 BPM
//   · A-minor-pentatonic plucked motif, high register, quick decay
//   · a thin two-partial "shimmer" that rises with the picture
//   · clean instrument cues on every act cut, hand-placed
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const RATE = 48000;
const SECONDS = 45;
const COUNT = RATE * SECONDS;
const TAU = Math.PI * 2;
const BPM = 84;
const BEAT = 60 / BPM;

const dest = path.join(root, "public/audio/modi-cold-score.wav");

/** Deterministic noise floor for air and tick textures. */
const nz = (i) => {
  let x = Math.imul(i ^ 0x27d4eb2d, 0x165667b1);
  x ^= x >>> 15;
  x = Math.imul(x, 0x2545f491);
  x ^= x >>> 13;
  return ((x >>> 0) / 4294967296) * 2 - 1;
};

/* ── arrangement ───────────────────────────────────────────────────── */

const BASS = [
  [0, 6, 55.0],
  [6, 13, 55.0],
  [13, 23, 65.406],
  [23, 31, 55.0],
  [31, 38, 73.416],
  [38, 45, 55.0],
];
const bassAt = (t) => {
  const seg = BASS.find(([a, b]) => t >= a && t < b) ?? BASS[BASS.length - 1];
  const alt = Math.floor((t - seg[0]) / (BEAT * 2)) % 2 === 0 ? 1 : 0.756;
  return seg[2] * alt;
};

/* A minor pentatonic, three registers. The high register is the film's
   "instrument" voice; it only opens up once the line has been drawn. */
const PENTA = [440, 523.2511, 587.3295, 659.2551, 783.9909, 1046.502];
const PHRASE = [3, 4, 5, 4, 2, 3, 4, 5, 1, 2, 3, 4, 0, 1, 2, 3];

/** One plucked voice: fast attack, exponential decay, two odd partials. */
const pluck = (age, hz, decay) =>
  Math.exp(-age * decay) *
  (Math.sin(TAU * hz * age) +
    0.3 * Math.sin(TAU * hz * 2.01 * age) +
    0.1 * Math.sin(TAU * hz * 3.02 * age));

/** Level arc across the six acts — restrained open, widest in act V, and a
 *  deliberately quieter close so the brand lands rather than shouts. */
const SECTIONS = [
  [0, 6, 0.28],
  [6, 13, 0.48],
  [13, 23, 0.72],
  [23, 31, 0.72],
  [31, 38, 0.88],
  [38, 45, 0.6],
];
const level = (t) =>
  SECTIONS.reduce((acc, [a, b, g]) => {
    const fade = 0.5;
    if (t < a - fade || t > b + fade) return acc;
    const inRamp = Math.min(1, Math.max(0, (t - (a - fade)) / fade));
    const outRamp = Math.min(1, Math.max(0, (b + fade - t) / fade));
    return Math.max(acc, g * Math.min(inRamp, outRamp));
  }, 0);

/* Cues, aligned to the act cuts at 6 / 13 / 23 / 31 / 38 s. */
const CUES = [
  [6.0, "hit", 0.3, 164.81],
  [6.45, "tick", 0.16, 1760],
  [12.6, "riser", 0.05, 0],
  [13.0, "tick", 0.15, 1318.5],
  [22.75, "riser", 0.045, 0],
  [23.0, "hit", 0.16, 220],
  [26.9, "tick", 0.12, 1567.98],
  [30.9, "tick", 0.15, 1046.5],
  [32.4, "tick", 0.13, 1318.5],
  [33.35, "tick", 0.13, 1567.98],
  [34.3, "tick", 0.13, 1760],
  [35.25, "tick", 0.13, 2093],
  [37.5, "riser", 0.075, 0],
  [38.0, "hit", 0.34, 110],
  [38.35, "tick", 0.2, 880],
  [41.8, "airout", 0.09, 0],
  [43.6, "tick", 0.11, 659.26],
];

const data = Buffer.alloc(44 + COUNT * 4);
data.write("RIFF");
data.writeUInt32LE(data.length - 8, 4);
data.write("WAVEfmt ", 8);
data.writeUInt32LE(16, 16);
data.writeUInt16LE(1, 20);
data.writeUInt16LE(2, 22);
data.writeUInt32LE(RATE, 24);
data.writeUInt32LE(RATE * 4, 28);
data.writeUInt16LE(4, 32);
data.writeUInt16LE(16, 34);
data.write("data", 36);
data.writeUInt32LE(COUNT * 4, 40);

let peak = 0;
for (let i = 0; i < COUNT; i++) {
  const t = i / RATE;
  const head = Math.min(1, t / 1.2);
  const tail = Math.min(1, Math.max(0, (44.8 - t) / 1.2));
  const master = head * tail * level(t);
  let l = 0;
  let r = 0;
  const add = (v, pan = 0.5) => {
    l += v * (1 - pan) * 1.5;
    r += v * pan * 1.5;
  };

  // 1. Sub bass: pure sine plus a touch of the octave, always centred.
  //    Pulled down in the closing act so the brand lands quietly.
  const bass = bassAt(t);
  const bassEnv =
    0.055 *
    (t >= 38 ? 0.62 : 1) *
    (0.72 + 0.28 * Math.exp(-(((t * BPM) / 60) % 2) * 2.2));
  add(master * bassEnv * Math.sin(TAU * bass * t), 0.5);
  add(master * bassEnv * 0.3 * Math.sin(TAU * bass * 2 * t), 0.5);

  // 2. Ambient air: a slow, very quiet filtered-noise bed.
  const airAmp =
    0.006 * master * (t < 13 ? 0.5 : 1) * (t >= 38 ? 0.55 : 1);
  add(airAmp * nz(i), 0.42 + 0.12 * Math.sin(t * 0.23));
  add(airAmp * nz(i + 991), 0.58 - 0.12 * Math.sin(t * 0.23));

  // 3. Shimmer: two partials a fifth apart, rising across the film.
  const shimmer =
    0.011 *
    master *
    Math.min(1, Math.max(0, (t - 5) / 12)) *
    (t >= 38 ? 0.5 : 1);
  add(shimmer * Math.sin(TAU * 1318.5 * t + Math.sin(t * 0.7)), 0.32);
  add(shimmer * 0.8 * Math.sin(TAU * 1975.5 * t), 0.68);

  // 4. Plucked motif: 8th notes from 6 s, 16ths from 31 s, thinning at 41 s.
  if (t >= 6 && t < 42.5) {
    const div = t >= 31 ? 4 : 2;
    const step = (t * BPM * div) / 60;
    const idx = Math.floor(step);
    const age = (step - idx) * (60 / (BPM * div));
    const note = PENTA[PHRASE[idx % PHRASE.length]];
    const reg = t < 13 ? 0.5 : t < 31 ? 0.75 : 1;
    const gain = (t >= 41 ? 0.4 : 1) * 0.03 * (t < 13 ? 0.7 : 1);
    const pan = 0.5 + 0.34 * Math.sin(idx * 1.31);
    add(gain * pluck(age, note * reg, 11), Math.min(0.9, Math.max(0.1, pan)));
  }

  // 5. Cues.
  for (const [at, kind, g, hz] of CUES) {
    const age = t - at;
    if (age < 0 || age > 3.5) continue;
    if (kind === "hit") {
      add(g * master * Math.exp(-age * 5.2) * Math.sin(TAU * hz * age), 0.5);
      add(
        g * master * 0.4 * Math.exp(-age * 2.4) * Math.sin(TAU * hz * 0.5 * age),
        0.5,
      );
    } else if (kind === "tick") {
      add(g * master * Math.exp(-age * 55) * pluck(age, hz, 55), 0.4);
    } else if (kind === "riser") {
      const p = Math.min(1, age / (at === 37.5 ? 1.5 : 0.45));
      add(
        g * Math.pow(p, 1.6) * (1 - Math.pow(p, 7)) * nz(i + 77),
        0.5 + 0.2 * p,
      );
    } else if (kind === "airout") {
      const p = Math.min(1, age / 2.4);
      add(g * Math.sin(Math.PI * p) * nz(i + 313), 0.5);
    }
  }

  // 6. Brand tail: a long, restrained bell under the closing wipe.
  if (t >= 38) {
    const age = t - 38;
    add(0.042 * master * pluck(age, 110, 1.3), 0.5);
    add(0.026 * master * pluck(age, 164.81, 1.1), 0.5);
  }

  const cl = Math.tanh(l * 1.3);
  const cr = Math.tanh(r * 1.3);
  peak = Math.max(peak, Math.abs(cl), Math.abs(cr));
  data.writeInt16LE(Math.round(cl * 32760), 44 + i * 4);
  data.writeInt16LE(Math.round(cr * 32760), 46 + i * 4);
}

fs.mkdirSync(path.dirname(dest), { recursive: true });
fs.writeFileSync(dest, data);
console.log(
  JSON.stringify({
    file: path.relative(root, dest),
    sampleRate: RATE,
    channels: 2,
    duration: SECONDS,
    bpm: BPM,
    peak: Number(peak.toFixed(3)),
    cues: CUES.length,
    origin: "Original procedural synthesis; no third-party samples or library music",
  }),
);
