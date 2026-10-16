// Original deterministic electronic score, synthesized without sampled music.
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const rate = 48000,
  seconds = 45,
  count = rate * seconds;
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
const tau = 2 * Math.PI;
const env = (t, start, attack, release) =>
  t < start
    ? 0
    : (1 - Math.exp(-(t - start) / attack)) * Math.exp(-(t - start) / release);
const notes = [
  293.6648, 440, 523.2511, 659.2551, 587.3295, 440, 349.2282, 523.2511,
];
let peak = 0;
for (let i = 0; i < count; i++) {
  const t = i / rate;
  const global =
    Math.min(1, t / 2.8) * Math.min(1, Math.max(0, (44.8 - t) / 1.8));
  const active =
    t < 6 ? 0.25 : t < 13 ? 0.5 : t < 31 ? 0.75 : t < 38 ? 0.9 : 0.65;
  let left = 0,
    right = 0;
  // Slow, low-register suspended pad; intentionally no borrowed melody.
  for (const [j, hz] of [146.8324, 220, 261.6256, 329.6276].entries()) {
    const pulse = 0.75 + 0.25 * Math.sin(t * 0.37 + j);
    const a = 0.023 * pulse * (1 - Math.exp(-t / 3));
    left += a * Math.sin(tau * (hz * 0.5) * t + j * 0.7);
    right += a * Math.sin(tau * (hz * 0.5005) * t + j * 0.7);
  }
  if (t >= 6 && t < 38) {
    const beat = (t - 6) % 0.625;
    const kick =
      0.105 *
      Math.exp(-beat * 18) *
      Math.sin(tau * (46 * beat + 4 * (1 - Math.exp(-beat * 35))));
    left += kick * active;
    right += kick * active;
    const tick =
      0.014 *
      Math.exp(-beat * 65) *
      (Math.sin(t * 17333) + 0.4 * Math.sin(t * 23881));
    left += tick * active;
    right += tick * active;
  }
  if (t >= 13 && t < 38) {
    const tick = (t - 13) / 0.3125;
    const index = Math.floor(tick);
    const age = (tick - index) * 0.3125;
    const hz = notes[index % notes.length];
    const note =
      0.038 *
      (1 - Math.exp(-age * 140)) *
      Math.exp(-age * 10) *
      Math.sin(tau * hz * t);
    const pan = 0.5 + 0.35 * Math.sin(index * 1.7);
    left += note * (1 - pan) * 1.5;
    right += note * pan * 1.5;
  }
  for (const event of [6, 13, 23, 31, 38]) {
    const age = t - event;
    if (age >= 0 && age < 3) {
      const ping =
        env(t, event, 0.015, 1.05) *
        0.07 *
        (Math.sin(tau * 880 * age) + 0.3 * Math.sin(tau * 1320 * age));
      left += ping * 0.6;
      right += ping * 0.6;
      const low = env(t, event, 0.015, 0.5) * 0.095 * Math.sin(tau * 55 * age);
      left += low;
      right += low;
    }
    if (age > -0.8 && age < 0.2) {
      const whoosh =
        0.013 *
        Math.exp(-Math.pow((age + 0.05) / 0.32, 2)) *
        (Math.sin(t * 8191) + 0.4 * Math.sin(t * 12017));
      left += whoosh;
      right += whoosh * 0.8;
    }
  }
  const l = Math.tanh(left * global * 1.55),
    r = Math.tanh(right * global * 1.55);
  peak = Math.max(peak, Math.abs(l), Math.abs(r));
  data.writeInt16LE(Math.round(l * 32760), 44 + i * 4);
  data.writeInt16LE(Math.round(r * 32760), 46 + i * 4);
}
fs.mkdirSync(path.join(root, "public/audio"), { recursive: true });
fs.writeFileSync(path.join(root, "public/audio/modi-original-score.wav"), data);
console.log(
  JSON.stringify({
    sampleRate: rate,
    channels: 2,
    duration: seconds,
    peak,
    origin: "Original procedural synthesis; no third-party samples",
  }),
);
