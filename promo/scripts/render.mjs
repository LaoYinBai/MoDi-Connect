import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { spawnSync } from "node:child_process";
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
process.chdir(root);
const mode = process.argv[2] ?? "full";
const browser =
  process.env.MODI_PROMO_BROWSER ??
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe";
const ffmpeg = process.env.FFMPEG ?? "ffmpeg";
const run = (exe, args) => {
  const p = spawnSync(exe, args, {
    cwd: root,
    stdio: "inherit",
    windowsHide: true,
  });
  if (p.error) throw p.error;
  if (p.status !== 0) throw new Error(`${exe} exited ${p.status}`);
};
fs.mkdirSync("output", { recursive: true });
fs.mkdirSync(".render", { recursive: true });
run(process.execPath, ["scripts/audio.mjs"]);
const composition = mode === "proof" ? "MotionProof" : "MoDiPromo";
const silent =
  mode === "proof" ? ".render/proof-silent.mp4" : ".render/promo-silent.mp4";
if (mode !== "finalize")
  run(process.execPath, [
    "node_modules/@remotion/cli/remotion-cli.js",
    "render",
    "src/index.ts",
    composition,
    silent,
    "--codec=h264",
    "--pixel-format=yuv420p",
    "--crf=18",
    "--concurrency=2",
    `--browser-executable=${browser}`,
    ...(mode === "proof" ? [`--scale=${2 / 3}`] : []),
  ]);
const destination =
  mode === "proof" ? "output/motion-proof.mp4" : "output/modi-promo.mp4";
run(ffmpeg, [
  "-hide_banner",
  "-y",
  "-i",
  silent,
  ...(mode === "proof" ? ["-ss", "13"] : []),
  "-i",
  "public/audio/modi-original-score.wav",
  "-map",
  "0:v:0",
  "-map",
  "1:a:0",
  "-vf",
  "scale=in_range=auto:out_range=tv,format=yuv420p",
  "-c:v",
  "libx264",
  "-preset",
  "medium",
  "-crf",
  "17",
  "-pix_fmt",
  "yuv420p",
  "-color_range",
  "tv",
  "-colorspace",
  "bt709",
  "-color_primaries",
  "bt709",
  "-color_trc",
  "bt709",
  "-af",
  "loudnorm=I=-18:TP=-2:LRA=10",
  "-c:a",
  "aac",
  "-ar",
  "48000",
  "-b:a",
  "192k",
  "-t",
  mode === "proof" ? "10" : "45",
  "-movflags",
  "+faststart",
  destination,
]);
if (mode !== "proof")
  run(ffmpeg, [
    "-hide_banner",
    "-y",
    "-i",
    "output/modi-promo.mp4",
    "-vf",
    "scale=1280:720",
    "-c:v",
    "libx264",
    "-preset",
    "fast",
    "-crf",
    "27",
    "-pix_fmt",
    "yuv420p",
    "-c:a",
    "aac",
    "-b:a",
    "128k",
    "-movflags",
    "+faststart",
    "output/modi-preview.mp4",
  ]);
