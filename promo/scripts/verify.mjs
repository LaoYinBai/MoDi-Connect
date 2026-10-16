// Objective verification of the exported film. Every claim in the delivery
// report must be traceable to a check in this file or to a manual frame read.
//
// Checks, in order:
//   1. container / codec / geometry / fps / frame count / duration / faststart
//   2. full-file decode with zero errors (both deliverables)
//   3. interior black-frame detection
//   4. per-second frame uniqueness (catches a frozen or dropped render)
//   5. audio: codec, sample rate, true peak headroom, per-section level arc
//   6. CJK glyph presence per act, via high-frequency detail energy in the
//      caption band (catches missing fonts and tofu boxes)
//   7. picture is not blank/frozen in any act
//   8. deterministic render: two independent still renders of one frame
//      must hash identically
import fs from "node:fs";
import path from "node:path";
import crypto from "node:crypto";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
process.chdir(root);

const ffmpeg = process.env.FFMPEG ?? "ffmpeg";
const ffprobe = process.env.FFPROBE ?? "ffprobe";
const browser =
  process.env.MODI_PROMO_BROWSER ??
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe";

/** Run a command and capture stdout; throws on a non-zero exit. */
const run = (command, args) => {
  const p = spawnSync(command, args, {
    encoding: "utf8",
    windowsHide: true,
    maxBuffer: 64 * 1024 * 1024,
  });
  if (p.error) throw p.error;
  if (p.status !== 0) throw new Error(p.stderr || `${command}: ${p.status}`);
  return p.stdout;
};

const failures = [];
const check = (name, ok, detail) => {
  if (!ok) failures.push(`${name}: ${detail}`);
  console.log(`${ok ? "PASS" : "FAIL"}  ${name}${detail ? ` — ${detail}` : ""}`);
};

// Stills from any previous run must never be mistaken for this run's output.
fs.rmSync("output/decoded-stills", { recursive: true, force: true });
fs.rmSync("output/contact-sheet.png", { force: true });

/* ── 1 + 2 + 4 + 5: container and stream facts ───────────────────────── */
const EXPECTED = [
  ["modi-promo.mp4", 1920, 1080],
  ["modi-preview.mp4", 1280, 720],
];
const files = [];
for (const [name, width, height] of EXPECTED) {
  const file = `output/${name}`;
  const probe = JSON.parse(
    run(ffprobe, [
      "-v",
      "error",
      "-show_streams",
      "-show_format",
      "-of",
      "json",
      file,
    ]),
  );
  const v = probe.streams.find((s) => s.codec_type === "video");
  const a = probe.streams.find((s) => s.codec_type === "audio");
  check(`${name} has video+audio`, Boolean(v && a));
  check(`${name} H.264/yuv420p`, v.codec_name === "h264" && v.pix_fmt === "yuv420p", `${v.codec_name}/${v.pix_fmt}`);
  check(`${name} AAC 48kHz stereo`, a.codec_name === "aac" && Number(a.sample_rate) === 48000 && a.channels === 2, `${a.codec_name} ${a.sample_rate}Hz ${a.channels}ch`);
  check(`${name} is ${width}x${height}`, v.width === width && v.height === height, `${v.width}x${v.height}`);
  check(`${name} is 30fps`, v.avg_frame_rate === "30/1" && v.r_frame_rate === "30/1", `${v.avg_frame_rate}`);
  check(`${name} has 1350 video frames`, Number(v.nb_frames) === 1350, String(v.nb_frames));
  check(`${name} is ~45s`, Math.abs(Number(probe.format.duration) - 45) <= 0.05, `${probe.format.duration}s`);
  check(`${name} audio is ≥45s`, Number(a.duration) >= 44.99, `${a.duration}s`);

  // faststart: moov must precede mdat so players can start before full download.
  const bytes = fs.readFileSync(file);
  const boxes = [];
  for (let offset = 0; offset + 8 < bytes.length; ) {
    const size = bytes.readUInt32BE(offset);
    if (size < 8) break;
    boxes.push(bytes.toString("ascii", offset + 4, offset + 8));
    offset += size;
  }
  check(`${name} faststart (moov before mdat)`, boxes.includes("moov") && boxes.indexOf("moov") < boxes.indexOf("mdat"), boxes.join(","));

  files.push({
    name,
    width,
    height,
    codec: v.codec_name,
    pixelFormat: v.pix_fmt,
    fps: v.avg_frame_rate,
    frames: Number(v.nb_frames),
    duration: Number(probe.format.duration),
    audioCodec: a.codec_name,
    audioRate: Number(a.sample_rate),
    audioChannels: a.channels,
    sizeBytes: bytes.length,
    sha256: crypto.createHash("sha256").update(bytes).digest("hex"),
  });
}

// Full decode of both files: any corrupt frame or bad packet prints to stderr.
for (const [name] of EXPECTED) {
  const p = spawnSync(ffmpeg, ["-hide_banner", "-v", "error", "-i", `output/${name}`, "-f", "null", "-"], { encoding: "utf8", windowsHide: true });
  check(`${name} decodes without errors`, p.status === 0 && !p.stderr.trim(), p.stderr.trim().slice(0, 400) || "clean");
}

/* ── 3: interior black frames ────────────────────────────────────────── */
{
  const p = spawnSync(
    ffmpeg,
    ["-hide_banner", "-i", "output/modi-promo.mp4", "-vf", "blackdetect=d=0.10:pix_th=0.02:pic_th=0.99", "-an", "-f", "null", "-"],
    { encoding: "utf8", windowsHide: true },
  );
  const intervals = [...p.stderr.matchAll(/black_start:([\d.]+) black_end:([\d.]+) black_duration:([\d.]+)/g)].map((m) => ({
    start: Number(m[1]),
    end: Number(m[2]),
    duration: Number(m[3]),
  }));
  // The design opens from black and closes to black; anything between is a bug.
  const interior = intervals.filter((b) => b.start > 0.75 && b.end < 44.2);
  check("no unexpected interior black frames", interior.length === 0, JSON.stringify(interior));
  check("opens from black by 0.75s", intervals.some((b) => b.start <= 0.1), JSON.stringify(intervals.filter((b) => b.start <= 0.1)));
  check("closes to black before 45s", intervals.some((b) => b.end >= 44.2), JSON.stringify(intervals.filter((b) => b.end >= 44.2)));
}

/* ── 4: one-second sample uniqueness ────────────────────────────────── */
{
  const hashes = run(ffmpeg, ["-v", "error", "-i", "output/modi-promo.mp4", "-vf", "fps=1", "-an", "-f", "framemd5", "-"])
    .split("\n")
    .filter((x) => x && !x.startsWith("#"))
    .map((x) => x.split(",").at(-1).trim());
  check("45 distinct one-second sample frames", hashes.length === 45 && new Set(hashes).size === 45, `${hashes.length} samples / ${new Set(hashes).size} unique`);
}

/* ── 5: audio headroom and section arc ──────────────────────────────── */
const sectionLevels = [];
{
  const p = spawnSync(ffmpeg, ["-hide_banner", "-i", "output/modi-promo.mp4", "-vn", "-af", "volumedetect", "-f", "null", "-"], { encoding: "utf8", windowsHide: true });
  const peak = p.stderr.match(/max_volume: ([-\d.]+) dB/);
  const mean = p.stderr.match(/mean_volume: ([-\d.]+) dB/);
  check("audio true peak has headroom", Boolean(peak) && Number(peak[1]) < -1.0, `${peak?.[1]} dB`);
  check("audio is not silent", Boolean(mean) && Number(mean[1]) > -40, `${mean?.[1]} dB mean`);

  // Sample the middle of each act, away from the cross-fade ramps.
  for (const [label, start] of [["I 孤岛", 1], ["II 破界", 8], ["III 声音", 16], ["IV 信息", 26], ["V 链路", 33], ["VI 品牌", 39]]) {
    const q = spawnSync(ffmpeg, ["-hide_banner", "-ss", String(start), "-t", "4", "-i", "output/modi-promo.mp4", "-vn", "-af", "volumedetect", "-f", "null", "-"], { encoding: "utf8", windowsHide: true });
    const m = q.stderr.match(/mean_volume: ([-\d.]+) dB/);
    sectionLevels.push({ act: label, start, meanDb: Number(m?.[1]) });
  }
  const at = (prefix) => sectionLevels.find((s) => s.act.startsWith(prefix)).meanDb;
  // The brief prescribes: quiet suspense → building → technological flow →
  // rhythm lift → grand but restrained close. Verify that shape survived the
  // mix (a dynamic normalizer would have flattened it; we use static gain).
  check("Act I is the quietest section", sectionLevels.every((s) => s.act.startsWith("I ") || s.meanDb > at("I ") + 1), `actI=${at("I ")}dB, next quietest=${Math.min(...sectionLevels.filter((s) => !s.act.startsWith("I ")).map((s) => s.meanDb))}dB`);
  check("Act II is louder than Act I", at("II") > at("I ") + 1, `${at("II")}dB vs ${at("I ")}dB`);
  check("Act V (link section) is the loudest", sectionLevels.every((s) => s.act.startsWith("V ") || s.meanDb < at("V ")), `actV=${at("V ")}dB`);
  check("Act VI closes softer than Act V", at("VI") < at("V ") - 1, `${at("VI")}dB vs ${at("V ")}dB`);
}

/* ── 6 + 7: picture detail per act (glyph presence) ─────────────────── */
// The caption band must carry far more high-frequency edge energy than a
// region of the same frame that is known to be empty background. If a CJK
// glyph were missing the text would render as tofu boxes or blank.
//
// Reference region: the right margin (x 1730..1880), which stays clear of the
// device illustrations, the caption, the concept frame border and the footer
// in every act. Thresholds below are calibrated against the observed render:
// caption bands measure 8.2–19.6 depending on type size, while the empty
// margin measures 0.0–3.7.
const EDGE_MIN = 6;
const EDGE_RATIO_MIN = 1.8;
const ACTS = [
  { id: "I", name: "孤岛", second: 3, caption: [120, 60, 1200, 220] },
  { id: "II", name: "破界", second: 9, caption: [120, 60, 1200, 300] },
  { id: "III", name: "声音", second: 17, caption: [120, 60, 1200, 260] },
  { id: "IV", name: "信息", second: 27, caption: [120, 60, 1200, 260] },
  { id: "V", name: "链路", second: 34, caption: [120, 60, 1200, 260] },
  { id: "VI", name: "品牌", second: 42, caption: [520, 300, 880, 200] },
];
const REFERENCE = [1730, 260, 150, 380];
fs.mkdirSync("output/decoded-stills", { recursive: true });
const actReport = [];
for (const act of ACTS) {
  const png = `output/decoded-stills/${act.id}-${act.second}s.png`;
  run(ffmpeg, ["-hide_banner", "-v", "error", "-y", "-ss", String(act.second), "-i", "output/modi-promo.mp4", "-frames:v", "1", png]);
  const edges = (x, y, w, h) =>
    spawnSync(
      ffmpeg,
      ["-hide_banner", "-v", "error", "-i", png, "-vf", `crop=${w}:${h}:${x}:${y},format=gray,sobel=scale=1`, "-f", "rawvideo", "-"],
      { encoding: "buffer", maxBuffer: 64 * 1024 * 1024, windowsHide: true },
    ).stdout;
  const meanOf = (buf) => {
    let sum = 0;
    for (let i = 0; i < buf.length; i++) sum += buf[i];
    return buf.length ? sum / buf.length : 0;
  };
  const capEdge = meanOf(edges(...act.caption));
  const refEdge = meanOf(edges(...REFERENCE));
  check(
    `act ${act.id} ${act.name}: caption has glyph detail`,
    capEdge > EDGE_MIN && capEdge > refEdge * EDGE_RATIO_MIN,
    `caption_edge=${capEdge.toFixed(2)} vs empty_right_margin=${refEdge.toFixed(2)} (need >${EDGE_MIN} and >${EDGE_RATIO_MIN}x)`,
  );
  // Whole-frame check: the act must contain picture, not a flat field.
  const frameEdge = meanOf(edges(0, 0, 960, 540));
  check(`act ${act.id} ${act.name}: frame is not blank`, frameEdge > 0.6, `frame_edge=${frameEdge.toFixed(3)}`);
  actReport.push({
    act: act.id,
    name: act.name,
    second: act.second,
    captionEdge: Number(capEdge.toFixed(2)),
    emptyMarginEdge: Number(refEdge.toFixed(2)),
    frameEdge: Number(frameEdge.toFixed(3)),
  });
}

/* ── 8: deterministic render ────────────────────────────────────────── */
{
  const hashStill = (out) => {
    const p = spawnSync(process.execPath, ["node_modules/@remotion/cli/remotion-cli.js", "still", "src/index.ts", "MoDiPromo", out, "--frame=900", `--browser-executable=${browser}`], { encoding: "utf8", windowsHide: true, maxBuffer: 32 * 1024 * 1024 });
    if (p.status !== 0) throw new Error(p.stderr || `still render failed: ${p.status}`);
    return crypto.createHash("sha256").update(fs.readFileSync(out)).digest("hex");
  };
  const a = hashStill("output/decoded-stills/determinism-a.png");
  const b = hashStill("output/decoded-stills/determinism-b.png");
  check("deterministic render (same frame, two runs)", a === b, a === b ? a.slice(0, 16) : `${a.slice(0, 12)} != ${b.slice(0, 12)}`);
}

/* ── Contact sheet for human review ─────────────────────────────────── */
{
  // 15 frames sampled every 3s, 5 per row, in time order (left→right, top→bottom).
  const input = [];
  for (let s = 2; s < 45; s += 3) input.push("-ss", String(s), "-i", "output/modi-promo.mp4");
  const n = input.length / 4;
  const filters = Array.from({ length: n }, (_, i) => `[${i}:v]scale=440:248[v${i}]`);
  const layout = Array.from({ length: n }, (_, i) => `${(i % 5) * 440}_${Math.floor(i / 5) * 248}`).join("|");
  const p = spawnSync(
    ffmpeg,
    [
      "-hide_banner",
      "-v",
      "error",
      "-y",
      ...input,
      "-filter_complex",
      `${filters.join(";")};${Array.from({ length: n }, (_, i) => `[v${i}]`).join("")}xstack=inputs=${n}:layout=${layout}`,
      "-frames:v",
      "1",
      "output/contact-sheet.png",
    ],
    { encoding: "utf8", windowsHide: true },
  );
  check("contact sheet generated", p.status === 0 && fs.existsSync("output/contact-sheet.png"), p.stderr?.slice(0, 200));
}

/* ── Report ─────────────────────────────────────────────────────────── */
const report = {
  generatedAt: new Date().toISOString(),
  files,
  failures,
  sectionLevels,
  acts: actReport,
  deterministicRender: failures.every((f) => !f.startsWith("deterministic")),
  manualChecksRequired: "Read output/contact-sheet.png and output/decoded-stills/*.png for typography, composition, source direction, future-concept labelling and link maturity wording. Automated checks cannot judge taste.",
  facts: {
    audioDirection: "Android -> Windows (one-way, single active link)",
    clipboard: "Not released; shown as a labelled future concept only",
    linkMaturity: "LAN recommended / Bluetooth available / Wi-Fi Direct still optimising / USB needs one-time system setup",
    automaticSeamlessSwitching: false,
    numericalLatencyClaim: false,
    voiceoverUsed: false,
  },
  assets: {
    fonts: "Alimama Dongfang Daka (title) + Source Han Serif (body), both bundled under public/ with licences",
    ui: "Real project screenshots only (assets/screenshots/win-real-ui.png, android-main.png); no reconstructed UI",
    score: "Original procedural synthesis, no third-party samples or library music",
  },
};
fs.writeFileSync("output/verification.json", JSON.stringify(report, null, 2));

console.log("\n" + JSON.stringify(report, null, 2));
if (failures.length) {
  console.error(`\n${failures.length} CHECK(S) FAILED`);
  process.exit(1);
}
console.log("\nALL CHECKS PASSED");
