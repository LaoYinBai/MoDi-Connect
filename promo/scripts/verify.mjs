import fs from "node:fs";
import path from "node:path";
import crypto from "node:crypto";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
process.chdir(root);
const ffmpeg = process.env.FFMPEG ?? "ffmpeg";
const ffprobe = process.env.FFPROBE ?? "ffprobe";
const run = (command, args) => {
  const p = spawnSync(command, args, {
    encoding: "utf8",
    windowsHide: true,
    maxBuffer: 20 * 1024 * 1024,
  });
  if (p.error) throw p.error;
  if (p.status !== 0) throw new Error(p.stderr || `${command}: ${p.status}`);
  return p;
};
const files = [];
for (const [name, width, height] of [
  ["modi-promo.mp4", 1920, 1080],
  ["modi-preview.mp4", 1280, 720],
]) {
  const file = `output/${name}`;
  const p = JSON.parse(
    run(ffprobe, [
      "-v",
      "error",
      "-show_streams",
      "-show_format",
      "-of",
      "json",
      file,
    ]).stdout,
  );
  const v = p.streams.find((s) => s.codec_type === "video"),
    a = p.streams.find((s) => s.codec_type === "audio");
  if (
    !v ||
    !a ||
    v.codec_name !== "h264" ||
    a.codec_name !== "aac" ||
    v.width !== width ||
    v.height !== height ||
    v.avg_frame_rate !== "30/1" ||
    Number(v.nb_frames) !== 1350 ||
    Math.abs(Number(p.format.duration) - 45) > 0.05 ||
    v.pix_fmt !== "yuv420p" ||
    Number(a.sample_rate) !== 48000
  )
    throw new Error(`Invalid output format: ${name}`);
  const decode = run(ffmpeg, [
    "-hide_banner",
    "-v",
    "error",
    "-i",
    file,
    "-f",
    "null",
    "-",
  ]);
  if (decode.stderr.trim()) throw new Error(`Decode error: ${decode.stderr}`);
  const bytes = fs.readFileSync(file);
  const boxes = [];
  for (let offset = 0; offset + 8 < bytes.length; ) {
    const size = bytes.readUInt32BE(offset);
    if (size < 8) break;
    boxes.push(bytes.toString("ascii", offset + 4, offset + 8));
    offset += size;
  }
  if (
    boxes.indexOf("moov") < 0 ||
    boxes.indexOf("moov") > boxes.indexOf("mdat")
  )
    throw new Error(`Missing faststart: ${name}`);
  files.push({
    name,
    width,
    height,
    codec: v.codec_name,
    pixelFormat: v.pix_fmt,
    fps: v.avg_frame_rate,
    frames: Number(v.nb_frames),
    duration: Number(p.format.duration),
    audioCodec: a.codec_name,
    audioRate: Number(a.sample_rate),
    audioChannels: a.channels,
    decodeErrors: 0,
    faststart: true,
    sizeBytes: bytes.length,
    sha256: crypto.createHash("sha256").update(bytes).digest("hex"),
  });
}
const black = run(ffmpeg, [
  "-hide_banner",
  "-i",
  "output/modi-promo.mp4",
  "-vf",
  "blackdetect=d=0.12:pix_th=0.02:pic_th=0.99",
  "-an",
  "-f",
  "null",
  "-",
]).stderr;
const blackIntervals = [
  ...black.matchAll(
    /black_start:([\d.]+) black_end:([\d.]+) black_duration:([\d.]+)/g,
  ),
].map((m) => ({
  start: Number(m[1]),
  end: Number(m[2]),
  duration: Number(m[3]),
}));
const unexpectedBlack = blackIntervals.filter(
  (b) => b.start > 0.7 && b.end < 44,
);
if (unexpectedBlack.length)
  throw new Error(
    "Unexpected interior black interval: " + JSON.stringify(unexpectedBlack),
  );
const hashes = run(ffmpeg, [
  "-v",
  "error",
  "-i",
  "output/modi-promo.mp4",
  "-vf",
  "fps=1",
  "-an",
  "-f",
  "framemd5",
  "-",
])
  .stdout.split("\n")
  .filter((x) => x && !x.startsWith("#"))
  .map((x) => x.split(",").at(-1).trim());
if (new Set(hashes).size !== hashes.length)
  throw new Error("Duplicate one-second sample frames detected");
const audio = run(ffmpeg, [
  "-hide_banner",
  "-i",
  "output/modi-promo.mp4",
  "-vn",
  "-af",
  "volumedetect",
  "-f",
  "null",
  "-",
]).stderr;
const mean = audio.match(/mean_volume: ([-\d.]+) dB/),
  peak = audio.match(/max_volume: ([-\d.]+) dB/);
if (!peak || Number(peak[1]) >= -0.1)
  throw new Error("Audio peak lacks headroom");
fs.mkdirSync("output/decoded-stills", { recursive: true });
for (const second of [3, 9, 17, 27, 34, 42])
  run(ffmpeg, [
    "-hide_banner",
    "-v",
    "error",
    "-y",
    "-ss",
    String(second),
    "-i",
    "output/modi-promo.mp4",
    "-frames:v",
    "1",
    `output/decoded-stills/second-${second}.png`,
  ]);
const report = {
  files,
  blackIntervals,
  unexpectedInteriorBlackIntervals: 0,
  oneSecondSamples: hashes.length,
  uniqueSampleFrames: new Set(hashes).size,
  audioMeanDb: Number(mean?.[1]),
  audioPeakDb: Number(peak[1]),
  manualChecks:
    "Inspect decoded-stills for Chinese glyphs, clipping, source direction, future labels, link status. This automated report does not replace subjective full-motion/music review.",
  facts: {
    audioDirection: "Android -> Windows",
    clipboard: "Future concept, not released",
    p2p: "Stability improvements ongoing",
    automaticSeamlessSwitching: false,
    numericalLatencyClaim: false,
  },
  voiceoverUsed: false,
  score: "Original procedural synthesis, no external samples",
};
fs.writeFileSync("output/verification.json", JSON.stringify(report, null, 2));
console.log(JSON.stringify(report, null, 2));
