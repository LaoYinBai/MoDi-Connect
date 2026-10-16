import React from "react";
import {
  AbsoluteFill,
  interpolate,
  staticFile,
  useCurrentFrame,
  useVideoConfig,
} from "remotion";
import { loadFont } from "@remotion/fonts";

await Promise.all([
  loadFont({ family: "InkTitle", url: staticFile("fonts/InkTitle.ttf") }),
  loadFont({ family: "MoDiBody", url: staticFile("fonts/Body.otf") }),
]);

/**
 * Palette: cold white / deep graphite with a single ice-blue accent.
 * Ratios are intentional — blue never exceeds accent duty.
 */
export const INK = "#04070a"; // deepest wash
export const WHITE = "#eef4f7"; // cold white
export const PAPER = "#c9d6dd"; // paper-grey
export const BLUE = "#8fd2ef"; // ice-blue accent
export const BLUE_DIM = "#4d7f96";
export const GREY = "#7d8d99";

export const serif = "MoDiBody, serif";
export const titleFont = "InkTitle, MoDiBody, serif";
export const sans = "Segoe UI, MoDiBody, sans-serif";

export const clamp = (x: number) => Math.max(0, Math.min(1, x));
export const smooth = (x: number) => {
  const c = clamp(x);
  return c * c * (3 - 2 * c);
};
/** Overshoot-free ease-out with a longer tail than smooth(), for camera moves. */
export const easeOut = (x: number) => 1 - Math.pow(1 - clamp(x), 3);
export const mix = (a: number, b: number, t: number) => a + (b - a) * t;

export const seed = (i: number) => {
  const n = Math.sin(i * 127.1 + 311.7) * 43758.5453123;
  return n - Math.floor(n);
};

export const fade = (frame: number, duration: number) =>
  smooth(frame / 22) * (1 - smooth((frame - duration + 18) / 18));

/* ------------------------------------------------------------------ *
 * Deterministic value noise. No Math.random anywhere in this project,
 * so a render is bit-identical across runs and machines.
 * ------------------------------------------------------------------ */
export const vnoise = (x: number, y = 0, z = 0) => {
  const n = Math.sin(x * 127.1 + y * 311.7 + z * 74.7) * 43758.5453123;
  return n - Math.floor(n);
};
export const fbm = (x: number, y = 0, z = 0, octaves = 3) => {
  let sum = 0;
  let amp = 0.5;
  let norm = 0;
  for (let o = 0; o < octaves; o++) {
    sum += (vnoise(x * (1 << o), y * (1 << o), z + o * 3.3) * 2 - 1) * amp;
    norm += amp;
    amp *= 0.5;
  }
  return sum / norm;
};

/* ------------------------------------------------------------------ *
 * Ink mathematics
 *
 * An ink wash is a *field*, not an outline: dense where the brush
 * paused, feathered where it bled into wet paper. We model a blob as a
 * polar field — radius(angle) from a polar-noise sum — and then draw it
 * three ways: a dense core, several feathered bleeds, and radial
 * capillary strokes that read as paper fibres drinking the ink.
 * ------------------------------------------------------------------ */
const TAU = Math.PI * 2;
export const UCORE = 92; // samples per blob core

/** Rim radius of an ink blob at angle `phi`, in unit space. */
export const blobRadius = (
  phi: number,
  layer: number,
  time: number,
  grow: number,
  wob: number,
) => {
  let disp = 0;
  for (let h = 1; h <= 3; h++) {
    const k = [3, 5, 8][h - 1];
    disp +=
      (Math.sin(phi * k + layer * 1.9 + h * 2.3 + time * (0.07 + h * 0.025)) *
        0.6 +
        fbm(phi * k * 0.5 + h * 3.1, layer * 2.7, time * 0.045) * 0.4) /
      (k * 0.6);
  }
  // Capillary bleed makes the rim wander more as the wash reaches paper.
  return 1 + (grow * disp * 0.5 + (1 - grow) * disp * 0.14) * wob;
};

/** Filled ink shape: rim then a few inward folds for wet-edge structure. */
export const blobPathD = (
  cx: number,
  cy: number,
  rx: number,
  ry: number,
  layer: number,
  time: number,
  grow: number,
  wob: number,
) =>
  Array.from({ length: UCORE }, (_, i) => {
    const phi = (i / UCORE) * TAU;
    const r = blobRadius(phi, layer, time, grow, wob);
    const fold = 1 + 0.05 * Math.sin(phi * 5 + layer * 2.1 + time * 0.2);
    return `${i ? "L" : "M"}${(cx + Math.cos(phi) * rx * r * fold).toFixed(2)},${(
      cy +
      Math.sin(phi) * ry * r * fold
    ).toFixed(2)}`;
  }).join(" ") + " Z";

/** Ink density at a rim angle: dense core, thin bleeding edge. */
export const rimDensity = (
  phi: number,
  layer: number,
  time: number,
  layers: number,
) =>
  Math.pow(1 - layer / layers, 1.45) *
  (0.76 + 0.24 * fbm(phi * 3.1 + layer * 5.2, layer * 1.7, time * 0.5 + layer));

/**
 * A single settling ink bloom. Deterministic in (time, seed).
 * `grow` 0→1 slows to a stop, the way ink stops when the paper saturates.
 */
export const InkBloom: React.FC<{
  time: number;
  x?: number;
  y?: number;
  size?: number;
  squash?: number;
  strength?: number;
  grow?: number;
  seed?: number;
  layers?: number;
  accent?: number;
}> = ({
  time,
  x = 960,
  y = 560,
  size = 340,
  squash = 0.62,
  strength = 1,
  grow = 1,
  seed: s = 0,
  layers = 9,
  accent = 0.16,
}) => {
  const t = time + s * 3.1;
  const rx = size * (0.72 + grow * 0.6);
  const ry = rx * squash;
  // Very low per-layer alpha accumulates into a believable wash density.
  const base = 0.062 * strength;
  return (
    <g>
      {Array.from({ length: layers }, (_, layer) => {
        const lr = 1 - layer / (layers + 2.2);
        const wob = 0.05 + layer * 0.031;
        const d = blobPathD(x, y, rx * lr, ry * lr, layer, t, grow, wob);
        return (
          <path
            key={`f${layer}`}
            d={d}
            fill={layer === 0 ? "#141b21" : layer % 3 === 0 ? "#9fb0ba" : "#7d8d99"}
            opacity={base * Math.pow(1 - layer / layers, 0.75)}
          />
        );
      })}
      {Array.from({ length: layers - 1 }, (_, layer) => {
        const lr = 1 - layer / (layers + 1.4);
        const wob = 0.09 + layer * 0.038;
        const d = blobPathD(x, y, rx * lr, ry * lr, layer, t + 0.7, grow, wob);
        return (
          <path
            key={`r${layer}`}
            d={d}
            fill="none"
            stroke="#cdd8de"
            strokeWidth={0.7 + layer * 0.32}
            strokeOpacity={0.03 + layer * 0.014 * strength}
          />
        );
      })}
      {Array.from({ length: 72 }, (_, i) => {
        // Capillary bleed is sparse and uneven — most fibres are short, a few
        // run far. This is what separates an ink wash from a starburst.
        const phi = (i / 72) * TAU + fbm(i * 0.9, s * 3.4, 0.5) * 0.11;
        const r = blobRadius(phi, 0, t, grow, 0.16);
        const n = vnoise(i * 1.7, s);
        const q = n * n;
        const len =
          rx * (0.01 + q * 0.4) * (0.25 + grow * 0.75) * (1 - vnoise(i * 5.7, s * 1.9) * 0.72);
        if (len < rx * 0.012) return null;
        const ca = Math.cos(phi);
        const sa = Math.sin(phi);
        const bx = x + ca * rx * r * 0.88;
        const by = y + sa * ry * r * 0.88;
        return (
          <line
            key={`e${i}`}
            x1={bx}
            y1={by}
            x2={bx + ca * len * 2.1}
            y2={by + sa * len * 2.1 * squash}
            stroke={i % 5 === 0 ? BLUE : "#c7d3da"}
            strokeOpacity={rimDensity(phi, 0, t, layers) * (0.1 + accent * 0.34)}
            strokeWidth={0.4 + vnoise(i * 3.3, 9) * 0.75}
            strokeLinecap="round"
          />
        );
      })}
    </g>
  );
};

/**
 * A directional ink stroke: a tapering smeared swipe with a fast dark head
 * and a feathered tail. Used as connective tissue between two devices.
 */
export const InkBrush: React.FC<{
  time: number;
  from: [number, number];
  to: [number, number];
  width?: number; // overall thickness
  spread?: number; // how far the fibres fan out
  strength?: number;
  seed?: number;
  bow?: number; // lateral bow of the stroke, in px
  tail?: number; // 0..1 fraction of length that is feathered away
}> = ({
  time,
  from,
  to,
  width = 46,
  spread = 1,
  strength = 1,
  seed: s = 0,
  bow = 46,
  tail = 0.45,
}) => {
  const N = 74;
  const dx = to[0] - from[0];
  const dy = to[1] - from[1];
  const len = Math.hypot(dx, dy) || 1;
  const ux = dx / len;
  const uy = dy / len;
  const nx = -uy;
  const ny = ux;
  const point = (u: number, off: number, phase: number) => {
    const bowCurve = Math.sin(Math.PI * u) * bow;
    const wob = fbm(u * 4.2 + phase, s * 2.3, time * 0.35) * 22 * spread;
    return [
      from[0] + dx * u + nx * (bowCurve + wob + off),
      from[1] + dy * u + ny * (bowCurve + wob + off),
    ] as const;
  };
  // Taper: full thickness at the head, dissolving toward the tail.
  const thicknessAt = (u: number) =>
    width *
    Math.pow(Math.sin(Math.PI * (0.12 + u * 0.88)), 0.8) *
    (u < 1 - tail ? 1 : Math.pow(1 - (u - (1 - tail)) / tail, 1.6));
  const strands = 7;
  return (
    <g opacity={strength}>
      {Array.from({ length: strands }, (_, j) => {
        const off = ((j - (strands - 1) / 2) / strands) * width * 2.1 * spread;
        const pts = Array.from({ length: N }, (_, i) => {
          const u = i / (N - 1);
          const [px, py] = point(u, off * (0.5 + u * 0.7), j * 1.3);
          return `${i ? "L" : "M"}${px.toFixed(1)},${py.toFixed(1)}`;
        }).join(" ");
        return (
          <path
            key={j}
            d={pts}
            fill="none"
            stroke={j % 4 === 0 ? BLUE : "#d3dde2"}
            strokeWidth={j === 3 ? 7 : 1.1 + vnoise(j * 2.1, s) * 2.4}
            strokeOpacity={(j === 3 ? 0.07 : 0.1) * (1 - Math.abs(j - 3) / 5)}
            strokeLinecap="round"
          />
        );
      })}
      {Array.from({ length: 30 }, (_, i) => {
        const u = vnoise(i * 1.9, s * 7.1);
        const off =
          (vnoise(i * 3.7, s) - 0.5) * thicknessAt(u) * 2.6 * spread;
        const [px, py] = point(u, off, i * 0.7);
        return (
          <circle
            key={`d${i}`}
            cx={px}
            cy={py}
            r={0.6 + vnoise(i * 5.3, s) * 1.5}
            fill={i % 5 === 0 ? BLUE : WHITE}
            opacity={(0.15 + vnoise(i * 7.7, s) * 0.4) * strength}
          />
        );
      })}
    </g>
  );
};

/**
 * A data stream between two anchors. `progress` 0..1 drives how much of the
 * channel is established; particles always flow hot→cold.
 */
export const DataStream: React.FC<{
  time: number;
  from: [number, number];
  to: [number, number];
  progress: number;
  count?: number;
  spread?: number;
  speed?: number;
  accent?: number;
  seed?: number;
}> = ({
  time,
  from,
  to,
  progress,
  count = 190,
  spread = 1,
  speed = 1,
  accent = 0.16,
  seed: s = 0,
}) => {
  const dx = to[0] - from[0];
  const dy = to[1] - from[1];
  const midY = (u: number) =>
    from[1] +
    dy * u +
    Math.sin(u * Math.PI * 2 + time * 0.55) * 30 * Math.sin(Math.PI * u) * spread;
  const visible = smooth(progress);
  return (
    <g opacity={visible}>
      {Array.from({ length: 22 }, (_, j) => {
        const off = (j - 10.5) * 3.1 * spread;
        const d =
          Array.from({ length: 55 }, (_, i) => {
            const u = (i / 54) * visible;
            const y =
              midY(u) +
              Math.sin(Math.PI * u) *
                (off + Math.sin(u * 11 + time * 0.7 + j * 0.3) * 15) *
                spread;
            return `${i ? "L" : "M"}${(from[0] + dx * u).toFixed(1)},${y.toFixed(1)}`;
          }).join(" ") + (visible < 1 ? "" : "");
        return (
          <path
            key={j}
            d={d}
            fill="none"
            stroke={j % 7 === 0 ? BLUE : WHITE}
            strokeWidth={j === 10 ? 2.4 : 0.6}
            opacity={0.03 + (1 - Math.abs(j - 10.5) / 11) * 0.1}
          />
        );
      })}
      {Array.from({ length: count }, (_, i) => {
        let u =
          (vnoise(i * 1.31, s * 4.4) + time * (0.11 + vnoise(i * 2.7, s) * 0.1) * speed) %
          1;
        u = u * visible;
        const width = Math.sin(Math.PI * clamp(u / Math.max(visible, 0.001))) ;
        const y =
          midY(u) +
          (vnoise(i * 3.9, s * 2.2) - 0.5) * 130 * width * spread +
          Math.sin(time * 1.3 + i) * 5;
        const x = from[0] + dx * u;
        const alpha = (0.16 + vnoise(i * 5.1, s) * 0.7) * visible;
        return (
          <g key={`p${i}`} opacity={alpha}>
            <line
              x1={x - 4 - vnoise(i * 7.3, s) * 12}
              x2={x}
              y1={y}
              y2={y}
              stroke={i % 9 === 0 ? BLUE : WHITE}
              strokeWidth={vnoise(i * 9.1, s) * 1.5 + 0.35}
              strokeLinecap="round"
            />
          </g>
        );
      })}
      {Array.from({ length: Math.round(count * accent) }, (_, i) => {
        const u =
          ((vnoise(i * 11.7, s * 3.3) + time * 0.05) % 1) * visible;
        return (
          <circle
            key={`a${i}`}
            cx={from[0] + dx * u}
            cy={midY(u) + (vnoise(i * 13.1, s) - 0.5) * 90 * spread}
            r={1.6 + vnoise(i * 17.3, s) * 1.6}
            fill={BLUE}
            opacity={0.5 * visible}
          />
        );
      })}
    </g>
  );
};

/* ------------------------------------------------------------------ *
 * Atmosphere: three parallax dust fields + faint horizon. Cheap, but it
 * gives every scene a sense of depth behind the subject.
 * ------------------------------------------------------------------ */
export const Atmosphere: React.FC<{
  time: number;
  bright?: number;
  /** Master visibility, so the closing scene can dissolve into true black. */
  show?: number;
}> = ({ time, bright = 1, show = 1 }) => {
  if (show <= 0.001) return null;
  return (
    <AbsoluteFill style={{ background: INK, overflow: "hidden", opacity: show }}>
      <div
        style={{
          position: "absolute",
          inset: 0,
          background:
            "radial-gradient(ellipse at 50% 62%, #101b24 0%, #070d12 40%, #03060a 78%)",
          opacity: bright,
        }}
      />
      <svg
        width="1920"
        height="1080"
        viewBox="0 0 1920 1080"
        style={{ position: "absolute" }}
      >
        {[
          { n: 120, drift: 0.05, r: 0.55, o: 0.13, dy: 18 },
          { n: 64, drift: 0.12, r: 0.85, o: 0.2, dy: 30 },
          { n: 26, drift: 0.24, r: 1.35, o: 0.3, dy: 46 },
        ].map((layer, li) =>
          Array.from({ length: layer.n }, (_, i) => {
            const x =
              seed(i + 20 + li * 400) * 1920 +
              Math.sin(time * layer.drift + i) * layer.dy;
            const y =
              seed(i + 150 + li * 400) * 1080 +
              Math.cos(time * layer.drift * 1.2 + i) * layer.dy * 1.4;
            return (
              <circle
                key={`${li}-${i}`}
                cx={x}
                cy={y}
                r={(i % 9 === 0 ? 1.5 : layer.r) * (1 + li * 0.2)}
                fill={i % 17 === 0 ? BLUE : WHITE}
                opacity={layer.o * (0.4 + seed(i + 36 + li) * 0.6) * bright}
              />
            );
          }),
        )}
        <ellipse
          cx="960"
          cy="902"
          rx="700"
          ry="70"
          fill="none"
          stroke="#bccbd5"
          opacity=".04"
        />
        <path
          d="M 100 902 H 1820"
          stroke="#a8c4d2"
          strokeWidth=".6"
          opacity=".05"
        />
      </svg>
      {/* Vignette keeps the eye centred and adds print-like depth. */}
      <div
        style={{
          position: "absolute",
          inset: 0,
          background:
            "radial-gradient(ellipse at 50% 50%, rgba(0,0,0,0) 45%, rgba(0,0,0,0.55) 100%)",
          opacity: bright,
        }}
      />
    </AbsoluteFill>
  );
};

export const Caption: React.FC<{
  eyebrow: string;
  title: string;
  subtitle?: string;
  at?: number;
  titleSize?: number;
}> = ({ eyebrow, title, subtitle, at = 0, titleSize = 112 }) => {
  const f = useCurrentFrame() - at;
  return (
    <div
      style={{
        position: "absolute",
        top: 98,
        left: 128,
        right: 128,
        opacity: smooth(f / 25),
        transform: `translateY(${(1 - smooth(f / 35)) * 24}px)`,
        color: WHITE,
      }}
    >
      <div
        style={{
          fontFamily: sans,
          fontSize: 23,
          fontWeight: 300,
          letterSpacing: 7,
          color: BLUE,
          marginBottom: 24,
          opacity: 0.9,
        }}
      >
        {eyebrow}
      </div>
      <div
        style={{
          fontFamily: titleFont,
          fontSize: titleSize,
          lineHeight: 1.18,
          letterSpacing: 3,
          textShadow: "0 0 42px rgba(143,210,239,0.10)",
        }}
      >
        {title}
      </div>
      {subtitle && (
        <div
          style={{
            fontFamily: serif,
            fontSize: 36,
            color: "#9fb0bb",
            marginTop: 22,
            letterSpacing: 2,
          }}
        >
          {subtitle}
        </div>
      )}
    </div>
  );
};

export const Wave: React.FC<{
  x: number;
  y: number;
  width: number;
  time: number;
  amplitude?: number;
  opacity?: number;
  phase?: number;
  mirrored?: boolean;
}> = ({
  x,
  y,
  width,
  time,
  amplitude = 35,
  opacity = 1,
  phase = 0,
  mirrored = false,
}) => {
  const points = Array.from({ length: 181 }, (_, i) => {
    const u = i / 180;
    const a = Math.pow(Math.sin(Math.PI * u), 1.35);
    const v =
      Math.sin(u * 34 - time * 6 + phase) * 0.62 +
      Math.sin(u * 9 + time * 2.1 + phase * 0.5) * 0.38;
    const y2 = y + v * amplitude * a * (mirrored ? -1 : 1);
    return `${x + width * u},${y2}`;
  }).join(" ");
  return (
    <g opacity={opacity}>
      <polyline points={points} fill="none" stroke={BLUE} strokeWidth="9" opacity=".08" />
      <polyline points={points} fill="none" stroke={WHITE} strokeWidth="1.8" />
      <polyline
        points={points}
        fill="none"
        stroke={BLUE}
        strokeWidth="0.7"
        opacity=".5"
        transform={`translate(0 ${mirrored ? -7 : 7})`}
      />
    </g>
  );
};

// Device outlines are abstract product illustrations, not screenshots or fake app UI.
export const Device: React.FC<{
  kind: "phone" | "computer";
  x: number;
  y: number;
  scale?: number;
  time: number;
  active?: number;
  label?: string;
  dim?: number;
  rotate?: number;
}> = ({
  kind,
  x,
  y,
  scale = 1,
  time,
  active = 0,
  label,
  dim = 1,
  rotate = 0,
}) => {
  const w = kind === "phone" ? 190 : 440;
  const h = kind === "phone" ? 345 : 264;
  const o = 0.35 + dim * 0.65;
  return (
    <g
      transform={`translate(${x} ${y + Math.sin(time * 0.8) * 5}) rotate(${rotate}) scale(${scale})`}
      opacity={o}
    >
      <ellipse
        cx="0"
        cy={h / 2 + 43}
        rx={w * 0.62}
        ry="14"
        fill={BLUE}
        opacity=".05"
      />
      <rect
        x={-w / 2 + 6}
        y={-h / 2 + 9}
        width={w}
        height={h}
        rx={kind === "phone" ? 29 : 14}
        fill="#05090d"
        stroke="#293741"
        strokeWidth="1.1"
      />
      <rect
        x={-w / 2}
        y={-h / 2}
        width={w}
        height={h}
        rx={kind === "phone" ? 29 : 14}
        fill="#070d12"
        stroke="#a9b8c0"
        strokeWidth="1.6"
      />
      <rect
        x={-w / 2 + 10}
        y={-h / 2 + 11}
        width={w - 20}
        height={h - 22}
        rx={kind === "phone" ? 21 : 7}
        fill="#0a141e"
        stroke="#27333e"
        opacity=".9"
      />
      {kind === "phone" ? (
        <>
          <rect x="-24" y={-h / 2 + 19} width="48" height="5" rx="3" fill="#71818c" />
          <path
            d={`M -23 ${h / 2 - 18} H 23`}
            stroke="#6e7e8b"
            strokeWidth="3"
            strokeLinecap="round"
          />
        </>
      ) : (
        <>
          <path
            d={`M -16 ${h / 2 + 2} V ${h / 2 + 34} H -62 M 16 ${h / 2 + 2} V ${h / 2 + 34} H 62`}
            stroke="#899aa4"
            fill="none"
            strokeWidth="1.5"
          />
          <path d={`M -76 ${h / 2 + 37} H 76`} stroke="#c3cdd2" strokeWidth="2" />
        </>
      )}
      <circle
        cx="0"
        cy="-45"
        r="19"
        fill="none"
        stroke={BLUE}
        strokeWidth=".8"
        opacity={active * 0.7}
      />
      <circle cx="0" cy="-45" r="3" fill={BLUE} opacity={active} />
      {active > 0.01 && (
        <Wave
          x={-w * 0.34}
          y={12}
          width={w * 0.68}
          time={time}
          amplitude={kind === "phone" ? 26 : 38}
          opacity={active}
        />
      )}
      {label && (
        <text
          x="0"
          y={h / 2 + 95}
          textAnchor="middle"
          fill="#8f9eaa"
          fontFamily={sans}
          fontSize="25"
          letterSpacing="3"
        >
          {label}
        </text>
      )}
    </g>
  );
};

/**
 * A real product UI surface, presented as evidence rather than decoration.
 * The bitmap is the project's own screenshot — never a reconstruction.
 */
export const UIPlate: React.FC<{
  src: string;
  x: number;
  y: number;
  width: number;
  height: number;
  time: number;
  opacity?: number;
  radius?: number;
  caption?: string;
  zoom?: number;
  id: string;
  /** Optional source-space crop in pixels (x, y, width, height). */
  crop?: { x: number; y: number; w: number; h: number };
}> = ({
  src,
  x,
  y,
  width,
  height,
  time,
  opacity = 1,
  radius = 14,
  caption,
  zoom = 1,
  id,
  crop,
}) => {
  const zoomNow = zoom * (1 + 0.014 * Math.sin(time * 0.22));
  const clipId = `uip-clip-${id}`;
  const image = (
    <image
      href={src}
      x={(-width / 2) * zoomNow}
      y={(-height / 2) * zoomNow}
      width={width * zoomNow}
      height={height * zoomNow}
      preserveAspectRatio="xMidYMid slice"
    />
  );
  return (
    <g opacity={opacity} transform={`translate(${x} ${y})`}>
      <rect
        x={-width / 2 - 1}
        y={-height / 2 - 1}
        width={width + 2}
        height={height + 2}
        rx={radius + 1}
        fill="#0b1218"
      />
      <clipPath id={clipId}>
        <rect
          x={-width / 2}
          y={-height / 2}
          width={width}
          height={height}
          rx={radius}
        />
      </clipPath>
      <g clipPath={`url(#${clipId})`}>
        {crop ? (
          <svg
            x={-width / 2}
            y={-height / 2}
            width={width}
            height={height}
            viewBox={`${crop.x} ${crop.y} ${crop.w} ${crop.h}`}
            preserveAspectRatio="xMidYMid slice"
          >
            {image}
          </svg>
        ) : (
          image
        )}
        {/* Glass sweep reads as a live surface without faking UI state. */}
        <rect
          x={-width * 0.9 + ((time * 0.32) % 1.9) * width * 1.8}
          y={-height / 2}
          width={width * 0.28}
          height={height}
          fill="url(#uip-sweep)"
        />
      </g>
      <rect
        x={-width / 2}
        y={-height / 2}
        width={width}
        height={height}
        rx={radius}
        fill="none"
        stroke="#3c4c57"
        strokeWidth="1"
      />
      {caption && (
        <text
          x="0"
          y={height / 2 + 40}
          textAnchor="middle"
          fill="#8296a2"
          fontFamily={sans}
          fontSize="23"
          letterSpacing="3"
        >
          {caption}
        </text>
      )}
    </g>
  );
};

export const UIDefs: React.FC = () => (
  <defs>
    <linearGradient id="uip-sweep" x1="0" y1="0" x2="1" y2="0">
      <stop offset="0%" stopColor="#ffffff" stopOpacity="0" />
      <stop offset="50%" stopColor="#dff1fa" stopOpacity="0.055" />
      <stop offset="100%" stopColor="#ffffff" stopOpacity="0" />
    </linearGradient>
  </defs>
);

/** Shared defs for the film: reflection fade used by the floor plane. */
export const SceneDefs: React.FC = () => (
  <defs>
    <radialGradient id="refl" cx="50%" cy="0%" r="85%">
      <stop offset="0%" stopColor="#cfe0ea" stopOpacity="0.20" />
      <stop offset="45%" stopColor="#9fb4c0" stopOpacity="0.07" />
      <stop offset="100%" stopColor="#ffffff" stopOpacity="0" />
    </radialGradient>
  </defs>
);

/**
 * A floor plane that recedes to a wide vanishing line, plus a faint wet
 * reflection of whatever sits above it. This is what stops the device
 * compositions from floating in flat black.
 */
export const Floor: React.FC<{
  horizon?: number;
  time: number;
  opacity?: number;
  reflections?: { x: number; y: number; rx: number; ry: number }[];
}> = ({ horizon = 902, time, opacity = 1, reflections = [] }) => (
  <g opacity={opacity}>
    <path
      d={`M 0 ${horizon} H 1920`}
      stroke="#93aab8"
      strokeWidth="0.8"
      opacity=".13"
    />
    {Array.from({ length: 29 }, (_, i) => {
      const u = i / 28;
      const vx = 960 + (u - 0.5) * 2 * 1880;
      const nearY = horizon + 190 + Math.abs(u - 0.5) * 130;
      return (
        <path
          key={`v${i}`}
          d={`M ${960 + (u - 0.5) * 26} ${horizon} L ${vx} ${nearY}`}
          stroke="#8ea6b4"
          strokeWidth=".55"
          opacity={0.075 * (1 - Math.abs(u - 0.5) * 0.6)}
        />
      );
    })}
    {Array.from({ length: 9 }, (_, j) => {
      // Rows compress toward the horizon: a fake perspective, done by hand.
      const d = Math.pow(j / 8, 2.1);
      const y = horizon + 34 + d * 158;
      return (
        <path
          key={`h${j}`}
          d={`M ${160 - d * 520} ${y} H ${1760 + d * 520}`}
          stroke="#8ea6b4"
          strokeWidth=".55"
          opacity={0.05 + d * 0.055}
        />
      );
    })}
    {reflections.map((r, i) => (
      <ellipse
        key={`r${i}`}
        cx={r.x}
        cy={r.y}
        rx={r.rx}
        ry={r.ry}
        fill="url(#refl)"
        opacity=".5"
      />
    ))}
    {/* Slow drift of dust across the plane so it never looks like a still. */}
    {Array.from({ length: 18 }, (_, i) => {
      const p = (time * 0.06 + seed(i + 300)) % 1;
      const u = seed(i + 320);
      const y = horizon + 30 + p * p * 170;
      const x = 960 + (u - 0.5) * (300 + p * 1500);
      return (
        <circle
          key={`m${i}`}
          cx={x}
          cy={y}
          r={0.6 + p * 1.4}
          fill={i % 6 === 0 ? BLUE : WHITE}
          opacity={0.06 + p * 0.16}
        />
      );
    })}
  </g>
);

export const Footer: React.FC<{ text: string; accent?: boolean }> = ({
  text,
  accent = false,
}) => (
  <div
    style={{
      position: "absolute",
      left: 128,
      bottom: 74,
      color: accent ? BLUE : "#7d8d99",
      fontFamily: serif,
      fontSize: 26,
      letterSpacing: 2,
      opacity: accent ? 0.95 : 0.85,
    }}
  >
    {text}
  </div>
);

export const Scene: React.FC<{ children: React.ReactNode; fadeIn?: number }> = ({
  children,
  fadeIn = 22,
}) => {
  const f = useCurrentFrame();
  const { durationInFrames } = useVideoConfig();
  return (
    <AbsoluteFill
      style={{
        color: WHITE,
        fontFamily: serif,
        opacity:
          smooth(f / fadeIn) * (1 - smooth((f - durationInFrames + 18) / 18)),
      }}
    >
      {children}
    </AbsoluteFill>
  );
};

export const Reveal: React.FC<{
  children: React.ReactNode;
  at: number;
  style?: React.CSSProperties;
}> = ({ children, at, style }) => {
  const f = useCurrentFrame();
  return (
    <div
      style={{
        opacity: interpolate(f, [at, at + 24], [0, 1], {
          extrapolateLeft: "clamp",
          extrapolateRight: "clamp",
        }),
        transform: `translateY(${(1 - smooth((f - at) / 30)) * 15}px)`,
        ...style,
      }}
    >
      {children}
    </div>
  );
};
