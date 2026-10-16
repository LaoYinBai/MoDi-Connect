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

const run = (exe, args, quiet = false) => {
  const p = spawnSync(exe, args, {
    cwd: root,
    stdio: quiet ? ["ignore", "ignore", "inherit"] : "inherit",
    windowsHide: true,
  });
  if (p.error) throw p.error;
  if (p.status !== 0) throw new Error(`${exe} exited ${p.status}`);
};

fs.mkdirSync("output", { recursive: true });
fs.mkdirSync(".render", { recursive: true });

// The score is regenerated from source on every render, so the audio can
// never drift out of sync with the picture.
run(process.execPath, ["scripts/score.mjs"]);

/**
 * Measure the score once and apply a single static gain.
 *
 * Deliberately NOT dynamic loudnorm: this film is built as a restrained
 * opening that widens toward the close, and a time-varying normalizer
 * flattens exactly that shape. One gain from the integrated loudness keeps
 * the arc intact; the limiter only catches overshoot.
 */
const measureGain = (target = -18) => {
  const p = spawnSync(
    ffmpeg,
    [
      "-hide_banner",
      "-i",
      "public/audio/modi-cold-score.wav",
      "-af",
      `loudnorm=I=${target}:TP=-2:LRA=14:print_format=json`,
      "-f",
      "null",
      "-",
    ],
    { encoding: "utf8", windowsHide: true, maxBuffer: 16 * 1024 * 1024 },
  );
  if (p.error) throw p.error;
  if (p.status !== 0) throw new Error(p.stderr || `ffmpeg exited ${p.status}`);
  // loudnorm prints its summary to stderr, not stdout.
  const text = `${p.stdout}\n${p.stderr}`;
  const start = text.lastIndexOf("{");
  const end = text.lastIndexOf("}");
  if (start < 0 || end <= start) throw new Error("loudnorm summary not found");
  const json = JSON.parse(text.slice(start, end + 1));
  const gain = target - Number(json.input_i);
  console.log(
    JSON.stringify({
      measuredIntegratedLufs: Number(json.input_i),
      measuredTruePeakDb: Number(json.input_tp),
      measuredLoudnessRange: Number(json.input_lra),
      appliedGainDb: Number(gain.toFixed(2)),
      note: "single static gain — preserves the intended quiet-to-loud arc",
    }),
  );
  return gain.toFixed(2);
};

const remotion = (args) =>
  run(process.execPath, [
    "node_modules/@remotion/cli/remotion-cli.js",
    ...args,
    `--browser-executable=${browser}`,
  ]);

if (mode === "frames") {
  fs.mkdirSync("output/probe", { recursive: true });
  const frames = process.argv.slice(3).map(Number);
  for (const frame of frames)
    remotion([
      "still",
      "src/index.ts",
      "MoDiPromo",
      `output/probe/f${frame}.png`,
      `--frame=${frame}`,
    ]);
} else {
  const silent =
    mode === "proof" ? ".render/proof-silent.mp4" : ".render/silent.mp4";

  if (mode !== "finalize")
    remotion([
      "render",
      "src/index.ts",
      "MoDiPromo",
      silent,
      "--codec=h264",
      "--pixel-format=yuv420p",
      "--crf=18",
      "--concurrency=4",
      ...(mode === "proof"
        ? ["--scale=0.6666666666666666", "--frames=390-689"]
        : []),
    ]);

  const gainDb = measureGain();
  const destination =
    mode === "proof" ? "output/motion-proof.mp4" : "output/modi-promo.mp4";
  run(ffmpeg, [
    "-hide_banner",
    "-y",
    "-i",
    silent,
    ...(mode === "proof" ? ["-ss", "13"] : []),
    "-i",
    "public/audio/modi-cold-score.wav",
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
    // alimiter normalizes its output by default, which would undo the
    // static gain; level=false keeps the level and only catches overshoot.
    `volume=${gainDb}dB,alimiter=limit=0.7943:attack=5:release=80:level=false`,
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
}
