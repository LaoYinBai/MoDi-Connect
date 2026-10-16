// Objective verification of the exported film. Every number quoted in the
// delivery report must be reproducible from this file or from a manual read
// of the frames it writes out.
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

// Stills from any earlier run must never be mistaken for this run's output.
fs.rmSync("output/decoded", { recursive: true, force: true });
fs.rmSync("output/contact-sheet.png", { force: true });

/* ── 1. container facts ─────────────────────────────────────────────── */
const EXPECTED = [
  ["modi-promo.mp4", 1920, 1080],
  ["modi-preview.mp4", 1280, 720],
];
const files = [];
for (const [name, width, height] of EXPECTED) {
  const file = `output/${name}`;
  const probe = JSON.parse(
    run(ffprobe, ["-v", "error", "-show_streams", "-show_format", "-of", "json", file]),
  );
  const v = probe.streams.find((s) => s.codec_type === "video");
  const a = probe.streams.find((s) => s.codec_type === "audio");
  check(`${name} video+audio present`, Boolean(v && a));
  check(`${name} H.264 / yuv420p`, v.codec_name === "h264" && v.pix_fmt === "yuv420p", `${v.codec_name}/${v.pix_fmt}`);
  check(`${name} AAC 48 kHz stereo`, a.codec_name === "aac" && Number(a.sample_rate) === 48000 && a.channels === 2, `${a.codec_name} ${a.sample_rate}Hz ${a.channels}ch`);
  check(`${name} ${width}x${height}`, v.width === width && v.height === height, `${v.width}x${v.height}`);
  check(`${name} 30 fps`, v.avg_frame_rate === "30/1" && v.r_frame_rate === "30/1", v.avg_frame_rate);
  check(`${name} 1350 frames`, Number(v.nb_frames) === 1350, String(v.nb_frames));
  check(`${name} ~45.000 s video`, Math.abs(Number(v.duration) - 45) <= 0.01, `${v.duration}s`);
  check(`${name} audio >= 45 s`, Number(a.duration) >= 44.99, `${a.duration}s`);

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
    name, width, height, codec: v.codec_name, pixelFormat: v.pix_fmt,
    fps: v.avg_frame_rate, frames: Number(v.nb_frames),
    videoDuration: Number(v.duration), containerDuration: Number(probe.format.duration),
    audioCodec: a.codec_name, audioRate: Number(a.sample_rate), audioChannels: a.channels,
    sizeBytes: bytes.length,
    sha256: crypto.createHash("sha256").update(bytes).digest("hex"),
  });
}

/* ── 2. full decode ─────────────────────────────────────────────────── */
for (const [name] of EXPECTED) {
  const p = spawnSync(ffmpeg, ["-hide_banner", "-v", "error", "-i", `output/${name}`, "-f", "null", "-"], { encoding: "utf8", windowsHide: true });
  check(`${name} decodes without errors`, p.status === 0 && !p.stderr.trim(), p.stderr.trim().slice(0, 400) || "clean");
}

/* ── 3. black frames ────────────────────────────────────────────────── */
{
  const p = spawnSync(ffmpeg, ["-hide_banner", "-i", "output/modi-promo.mp4", "-vf", "blackdetect=d=0.10:pix_th=0.02:pic_th=0.99", "-an", "-f", "null", "-"], { encoding: "utf8", windowsHide: true });
  const intervals = [...p.stderr.matchAll(/black_start:([\d.]+) black_end:([\d.]+) black_duration:([\d.]+)/g)].map((m) => ({ start: Number(m[1]), end: Number(m[2]), duration: Number(m[3]) }));
  // The film opens from black and closes to black; anything between is a bug.
  const interior = intervals.filter((b) => b.start > 0.6 && b.end < 44.2);
  check("no unexpected interior black frames", interior.length === 0, JSON.stringify(interior));
  check("opens from black", intervals.some((b) => b.start <= 0.1), JSON.stringify(intervals.filter((b) => b.start <= 0.1)));
  check("closes to black before 45 s", intervals.some((b) => b.end >= 44.2), JSON.stringify(intervals.filter((b) => b.end >= 44.2)));
}

/* ── 4. per-second frame uniqueness ─────────────────────────────────── */
{
  const hashes = run(ffmpeg, ["-v", "error", "-i", "output/modi-promo.mp4", "-vf", "fps=1", "-an", "-f", "framemd5", "-"])
    .split("\n").filter((x) => x && !x.startsWith("#")).map((x) => x.split(",").at(-1).trim());
  check("45 distinct one-second sample frames", hashes.length === 45 && new Set(hashes).size === 45, `${hashes.length} samples / ${new Set(hashes).size} unique`);
}

/* ── 5. audio headroom and arc ──────────────────────────────────────── */
const sectionLevels = [];
{
  const p = spawnSync(ffmpeg, ["-hide_banner", "-i", "output/modi-promo.mp4", "-vn", "-af", "volumedetect", "-f", "null", "-"], { encoding: "utf8", windowsHide: true });
  const peak = p.stderr.match(/max_volume: ([-\d.]+) dB/);
  const mean = p.stderr.match(/mean_volume: ([-\d.]+) dB/);
  check("audio true peak has headroom", Boolean(peak) && Number(peak[1]) < -1.0, `${peak?.[1]} dB`);
  check("audio is not silent", Boolean(mean) && Number(mean[1]) > -40, `${mean?.[1]} dB mean`);

  for (const [label, start] of [["I 孤岛", 1], ["II 破界", 8], ["III 声音", 16], ["IV 信息", 26], ["V 链接", 33], ["VI 品牌", 39.5]]) {
    const q = spawnSync(ffmpeg, ["-hide_banner", "-ss", String(start), "-t", "4", "-i", "output/modi-promo.mp4", "-vn", "-af", "volumedetect", "-f", "null", "-"], { encoding: "utf8", windowsHide: true });
    const m = q.stderr.match(/mean_volume: ([-\d.]+) dB/);
    sectionLevels.push({ act: label, start, meanDb: Number(m?.[1]) });
  }
  const at = (p) => sectionLevels.find((s) => s.act.startsWith(p)).meanDb;
  check("Act I is the quietest section", sectionLevels.every((s) => s.act.startsWith("I ") || s.meanDb > at("I ") + 1), `actI=${at("I ")}dB`);
  check("Act II is louder than Act I", at("II") > at("I ") + 1, `${at("II")}dB vs ${at("I ")}dB`);
  check("Act V is the loudest section", sectionLevels.every((s) => s.act.startsWith("V ") || s.meanDb < at("V ")), `actV=${at("V ")}dB`);
  check("Act VI closes softer than Act V", at("VI") < at("V ") - 1, `${at("VI")}dB vs ${at("V ")}dB`);
}

/* ── 6. per-act picture checks ──────────────────────────────────────── */
// Caption band vs. the right-hand margin, which stays empty in every act.
// Calibrated against the observed render: bands measure ~9-20, margin ~0-2.
const EDGE_MIN = 6;
const EDGE_RATIO_MIN = 1.8;
const ACTS = [
  { id: "I", name: "孤岛", second: 3, caption: [120, 220, 1000, 300] },
  { id: "II", name: "破界", second: 9, caption: [120, 220, 1000, 320] },
  { id: "III", name: "声音", second: 17, caption: [120, 220, 1000, 400] },
  { id: "IV", name: "信息", second: 27, caption: [120, 220, 1000, 400] },
  { id: "V", name: "链接", second: 34, caption: [120, 220, 1000, 300] },
  { id: "VI", name: "品牌", second: 42, caption: [560, 560, 800, 280] },
];
const MARGIN = [1740, 300, 140, 380];
fs.mkdirSync("output/decoded", { recursive: true });
const actReport = [];
for (const act of ACTS) {
  const png = `output/decoded/act-${act.id}-${act.second}s.png`;
  run(ffmpeg, ["-hide_banner", "-v", "error", "-y", "-ss", String(act.second), "-i", "output/modi-promo.mp4", "-frames:v", "1", png]);
  const edges = (x, y, w, h) =>
    spawnSync(ffmpeg, ["-hide_banner", "-v", "error", "-i", png, "-vf", `crop=${w}:${h}:${x}:${y},format=gray,sobel=scale=1`, "-f", "rawvideo", "-"], { encoding: "buffer", maxBuffer: 64 * 1024 * 1024, windowsHide: true }).stdout;
  const meanOf = (buf) => {
    let s = 0;
    for (let i = 0; i < buf.length; i++) s += buf[i];
    return buf.length ? s / buf.length : 0;
  };
  const capEdge = meanOf(edges(...act.caption));
  const marginEdge = meanOf(edges(...MARGIN));
  check(`act ${act.id} ${act.name}: caption carries glyph detail`, capEdge > EDGE_MIN && capEdge > marginEdge * EDGE_RATIO_MIN, `caption_edge=${capEdge.toFixed(2)} vs empty_margin=${marginEdge.toFixed(2)}`);
  const frameEdge = meanOf(edges(0, 0, 960, 540));
  check(`act ${act.id} ${act.name}: frame is not blank`, frameEdge > 0.6, `frame_edge=${frameEdge.toFixed(3)}`);
  actReport.push({ act: act.id, name: act.name, second: act.second, captionEdge: Number(capEdge.toFixed(2)), emptyMarginEdge: Number(marginEdge.toFixed(2)), frameEdge: Number(frameEdge.toFixed(3)) });
}

/* ── 7. act boundaries are not black ────────────────────────────────── */
{
  const boundaries = [179, 180, 389, 390, 689, 690, 929, 930, 1139, 1140];
  const luma = [];
  for (const frame of boundaries) {
    const png = `output/decoded/cut-${frame}.png`;
    run(ffmpeg, ["-hide_banner", "-v", "error", "-y", "-i", "output/modi-promo.mp4", "-vf", `select=eq(n\\,${frame})`, "-frames:v", "1", png]);
    const raw = spawnSync(ffmpeg, ["-hide_banner", "-v", "error", "-i", png, "-vf", "scale=32:18,format=gray", "-f", "rawvideo", "-"], { encoding: "buffer", windowsHide: true }).stdout;
    let s = 0;
    for (let i = 0; i < raw.length; i++) s += raw[i];
    luma.push({ frame, meanLuma: Number((s / raw.length).toFixed(2)) });
  }
  const minimum = Math.min(...luma.map((l) => l.meanLuma));
  check("no act opens on a blank frame", minimum >= 0.4, `min mean luma at cuts = ${minimum}`);
  actReport.push({ cutLuma: luma });
}

/* ── 8. deterministic render ────────────────────────────────────────── */
{
  const still = (out) => {
    const p = spawnSync(process.execPath, ["node_modules/@remotion/cli/remotion-cli.js", "still", "src/index.ts", "MoDiPromo", out, "--frame=740", `--browser-executable=${browser}`], { encoding: "utf8", windowsHide: true, maxBuffer: 32 * 1024 * 1024 });
    if (p.status !== 0) throw new Error(p.stderr || `still render failed: ${p.status}`);
    return crypto.createHash("sha256").update(fs.readFileSync(out)).digest("hex");
  };
  const a = still("output/decoded/determinism-a.png");
  const b = still("output/decoded/determinism-b.png");
  check("deterministic render (same frame, two runs)", a === b, a === b ? a.slice(0, 16) : `${a.slice(0, 12)} != ${b.slice(0, 12)}`);
}

/* ── 9. contact sheet ───────────────────────────────────────────────── */
{
  const input = [];
  for (let s = 2; s < 45; s += 3) input.push("-ss", String(s), "-i", "output/modi-promo.mp4");
  const n = input.length / 4;
  const filters = Array.from({ length: n }, (_, i) => `[${i}:v]scale=440:248[v${i}]`);
  const layout = Array.from({ length: n }, (_, i) => `${(i % 5) * 440}_${Math.floor(i / 5) * 248}`).join("|");
  const p = spawnSync(ffmpeg, ["-hide_banner", "-v", "error", "-y", ...input, "-filter_complex", `${filters.join(";")};${Array.from({ length: n }, (_, i) => `[v${i}]`).join("")}xstack=inputs=${n}:layout=${layout}`, "-frames:v", "1", "output/contact-sheet.png"], { encoding: "utf8", windowsHide: true });
  check("contact sheet generated", p.status === 0 && fs.existsSync("output/contact-sheet.png"), p.stderr?.slice(0, 200));
}

/* ── report ─────────────────────────────────────────────────────────── */
const report = {
  generatedAt: new Date().toISOString(),
  designLanguage: "cold-white instrument — pure black, hairline white linework, 2.39:1 letterbox stage, one ice-blue active line",
  files,
  failures,
  sectionLevels,
  acts: actReport,
  manualChecksRequired: "Read output/contact-sheet.png and output/decoded/*.png for typography, composition, source direction, the future-concept labelling in act IV and the transport maturity wording in act V. Automated checks cannot judge taste.",
  facts: {
    audioDirection: "Android -> Windows (one-way, single active link)",
    clipboard: "Not released; act IV is labelled CONCEPT from first frame to last",
    linkMaturity: "LAN recommended / Bluetooth available / Wi-Fi Direct still optimising / USB needs one-time system setup",
    automaticSeamlessSwitching: false,
    numericalLatencyClaim: false,
    voiceoverUsed: false,
  },
  assets: {
    fonts: "Alimama Dongfang Daka (title) + Source Han Serif (body), bundled under public/ with licences",
    ui: "Real project screenshots only; the Android region is pre-cropped, never reconstructed",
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
