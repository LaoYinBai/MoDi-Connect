// Original deterministic electronic score + sound effects for the MoDi promo.
// Synthesized from first principles: no third-party samples, no library music,
// no borrowed melody. Deterministic in the sample index, so the WAV is
// byte-identical on every run and every machine.
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const rate = 48000;
const seconds = 45;
const count = rate * seconds;
const TAU = 2 * Math.PI;

/** Linear congruential generator: deterministic "noise" for texture beds. */
const rnd = (i) => {
  let x = Math.imul(i ^ 0x9e3779b9, 0x85ebca6b);
  x ^= x >>> 13;
  x = Math.imul(x, 0xc2b2ae35);
  x ^= x >>> 16;
  return (x >>> 0) / 4294967296;
};

/** Section gains, read at every instant so no crossfade clicks appear. */
const SECTIONS = [
  [0, 6, 0.34],
  [6, 13, 0.56],
  [13, 23, 0.8],
  [23, 31, 0.8],
  [31, 38, 0.94],
  [38, 45, 0.68],
];
const sectionGain = (t) =>
  SECTIONS.reduce((sum, [a, b, g]) => {
    const fade = 0.6;
    if (t < a - fade || t > b + fade) return sum;
    const rise = Math.min(1, Math.max(0, (t - (a - fade)) / fade));
    const fall = Math.min(1, Math.max(0, (b + fade - t) / fade));
    return Math.max(sum, g * Math.min(rise, fall));
  }, 0);

const env = (t, start, attack, release) =>
  t < start
    ? 0
    : (1 - Math.exp(-(t - start) / attack)) * Math.exp(-(t - start) / release);

/** Band-limited-ish resonant ping: three partials plus a fast attack. */
const ping = (age, hz, decay) =>
  Math.exp(-age * decay) *
  (Math.sin(TAU * hz * age) +
    0.22 * Math.sin(TAU * hz * 2.01 * age) +
    0.08 * Math.sin(TAU * hz * 3.02 * age));

// A suspended, unresolved chord: A minor add9 — open, technological, not sad.
const CHORD = [220, 261.6256, 329.6276, 440, 493.8833];
const ARP = [440, 523.2511, 659.2551, 783.9909, 659.2551, 523.2511, 587.3295, 493.8833, 440, 392, 329.6276, 440];

/** Effect cues, locked to the story beats: [time, kind, level, frequency]. */
const SFX = [
  [6.0, "impact", 0.34, 82], // ignition: the boundary breaks
  [6.55, "chime", 0.2, 1174.7], // connection confirmed
  [13.0, "whoosh", 0.16, 2600], // cut into the audio act
  [23.0, "sweep", 0.15, 3200], // clipboard particles leave the card
  [26.2, "chime", 0.13, 987.77], // particles re-form
  [31.0, "whoosh", 0.15, 2800], // into the link act
  [31.9, "tick", 0.16, 1318.5], // each link announces itself
  [32.85, "tick", 0.16, 1568.0],
  [33.8, "tick", 0.16, 1760.0],
  [34.75, "tick", 0.16, 2093.0],
  [38.0, "impact", 0.4, 65], // brand impact
  [38.3, "chime", 0.22, 880],
  [42.2, "whoosh", 0.13, 1500], // the closing wash
  [44.0, "chime", 0.12, 659.26],
];

const data = Buffer.alloc(44 + count * 4);
data.write("RIFF");
data.writeUInt32LE(data.length - 8, 4);
data.write("WAVEfmt ", 8);
data.writeUInt32LE(16, 16);
data.writeUInt16LE(1, 20);
data.writeUInt16LE(2, 22);
data.writeUInt32LE(rate, 24);
data.writeUInt32LE(rate * 4, 28);
data.writeUInt16LE(4, 32);
data.writeUInt16LE(16, 34);
data.write("data", 36);
data.writeUInt32LE(count * 4, 40);

let peak = 0;
for (let i = 0; i < count; i++) {
  const t = i / rate;
  const global = Math.min(1, t / 1.6) * Math.min(1, Math.max(0, (44.7 - t) / 1.4));
  const sec = sectionGain(t);
  let l = 0;
  let r = 0;
  const add = (v, pan = 0.5) => {
    l += v * (1 - pan) * 1.45;
    r += v * pan * 1.45;
  };

  // ── 1. Sub-bass bed. Felt more than heard; carries the suspense of Act I.
  const subAmp = 0.075 * (1 - Math.exp(-t / 2.6));
  const sub = sec * subAmp * (0.72 + 0.28 * Math.sin(t * 0.23));
  add(sub * Math.sin(TAU * 55 * t), 0.5);
  add(sub * 0.5 * Math.sin(TAU * 27.5 * t), 0.5);

  // ── 2. Pad: the suspended chord, slowly detuned between channels so it
  //       widens without any stereo processing.
  CHORD.forEach((hz, j) => {
    const breathe = 0.7 + 0.3 * Math.sin(t * 0.31 + j * 1.2);
    const a = 0.019 * breathe * (1 - Math.exp(-t / 3.4)) * sec;
    add(a * Math.sin(TAU * hz * t + j * 0.6), j % 2 === 0 ? 0.3 : 0.7);
    add(a * 0.7 * Math.sin(TAU * hz * 1.002 * t + j * 0.9), j % 2 === 0 ? 0.7 : 0.3);
  });

  // ── 3. Heartbeat pulse: half-time in Acts I-II, full pulse after 13s.
  const bpm = 96;
  const beat = (t * bpm) / 60;
  const bi = Math.floor(beat);
  const bAge = (beat - bi) * (60 / bpm);
  if (t >= 1.6) {
    const kickEnv = Math.exp(-bAge * 16);
    const sweep = 52 * 0.6 + 4 * (1 - Math.exp(-bAge * 30));
    const kick =
      0.115 *
      kickEnv *
      Math.sin(TAU * (sweep * bAge + 3 * (1 - Math.exp(-bAge * 24))));
    const halfTime = t < 13 ? (bi % 2 === 0 ? 1 : 0) : 1;
    const accent = bi % 4 === 0 ? 1 : 0.78;
    const g = t < 6 ? 0 : sec * halfTime * accent;
    add(kick * g, 0.5);
    // Hat: deterministic noise burst, dialled back until Act III.
    const hat = 0.011 * Math.exp(-bAge * 90) * (rnd(i) * 2 - 1);
    const hatGain = t < 13 ? 0 : t < 23 ? 0.5 : 1;
    add(hat * sec * hatGain, bi % 2 === 0 ? 0.62 : 0.38);
    // Off-beat 16th tick for the "flow" sections.
    if (t >= 13) {
      const s16 = (t * bpm * 4) / 60;
      const sAge = (s16 - Math.floor(s16)) * (60 / (bpm * 4));
      add(
        0.006 * Math.exp(-sAge * 170) * (rnd(i + 7) * 2 - 1) * sec,
        0.5,
      );
    }
  }

  // ── 4. Arpeggio: the "data in motion" motif, Acts III-V.
  if (t >= 13 && t < 41) {
    const step = 0.3125;
    const tick = (t - 13) / step;
    const idx = Math.floor(tick);
    const age = (tick - idx) * step;
    const hz = ARP[idx % ARP.length] * (t >= 31 ? 1.5 : 1);
    const note = 0.042 * (1 - Math.exp(-age * 150)) * Math.exp(-age * 9.5);
    const pan = 0.5 + 0.36 * Math.sin(idx * 1.7);
    add(note * ping(age, hz, 9.5), Math.min(0.92, Math.max(0.08, pan)));
  }

  // ── 5. Riser into the breakthrough, and into the brand close.
  for (const [start, dur, amount] of [
    [4.4, 1.7, 0.052],
    [36.2, 1.9, 0.062],
  ]) {
    const age = t - start;
    if (age >= 0 && age < dur) {
      const p = age / dur;
      const sweep = 180 * Math.pow(3.4, p);
      const noise = (rnd(i + 31) * 2 - 1) * 0.35;
      const amp = amount * Math.pow(p, 2.1) * (1 - Math.pow(p, 6));
      // A cheap one-pole filter on the noise bed opens up as the riser climbs.
      add(amp * (Math.sin(TAU * sweep * age) + noise), 0.5);
    }
  }

  // ── 6. Sound effects, locked to the story beats.
  for (const [at, kind, level, hz] of SFX) {
    const age = t - at;
    if (age < 0 || age > 4) continue;
    if (kind === "impact") {
      add(level * Math.exp(-age * 4.6) * Math.sin(TAU * hz * age), 0.5);
      add(level * 0.4 * Math.exp(-age * 2.2) * Math.sin(TAU * hz * 0.5 * age), 0.5);
    } else if (kind === "chime") {
      add(level * ping(age, hz, 3.4), 0.5);
      add(level * 0.5 * ping(age, hz * 1.5, 4.6), 0.62);
    } else if (kind === "tick") {
      add(level * Math.exp(-age * 42) * ping(age, hz, 42), 0.42);
    } else if (kind === "whoosh") {
      const p = Math.min(1, age / 1.1);
      const amp = level * Math.sin(Math.PI * p) * 0.9;
      add(amp * (rnd(i + 53) * 2 - 1), 0.5 + 0.22 * Math.sin(age * 5));
    } else if (kind === "sweep") {
      const p = Math.min(1, age / 1.6);
      const f = 300 * Math.pow(9, p);
      add(level * Math.sin(Math.PI * p) * Math.sin(TAU * f * age), 0.5 - p * 0.3);
    }
  }

  // ── 7. Brand tail: a long, restrained bell that decays through black.
  if (t >= 38) {
    const age = t - 38;
    add(0.05 * ping(age, 110, 1.5), 0.5);
    add(0.03 * ping(age, 164.81, 1.2), 0.5);
  }

  const cl = Math.tanh(l * global * 1.25);
  const cr = Math.tanh(r * global * 1.25);
  peak = Math.max(peak, Math.abs(cl), Math.abs(cr));
  data.writeInt16LE(Math.round(cl * 32760), 44 + i * 4);
  data.writeInt16LE(Math.round(cr * 32760), 46 + i * 4);
}

fs.mkdirSync(path.join(root, "public/audio"), { recursive: true });
fs.writeFileSync(path.join(root, "public/audio/modi-original-score.wav"), data);
console.log(
  JSON.stringify({
    sampleRate: rate,
    channels: 2,
    duration: seconds,
    peak: Number(peak.toFixed(3)),
    sections: SECTIONS.map(([a, b, g]) => `${a}-${b}s@${g}`),
    sfx: SFX.length,
    origin: "Original procedural synthesis; no third-party samples or library music",
  }),
);
