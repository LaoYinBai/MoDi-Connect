import React from "react";
import {
  AbsoluteFill,
  interpolate,
  staticFile,
  useCurrentFrame,
} from "remotion";
import { loadFont } from "@remotion/fonts";

await Promise.all([
  loadFont({ family: "InkTitle", url: staticFile("fonts/InkTitle.ttf") }),
  loadFont({ family: "MoDiBody", url: staticFile("fonts/Body.otf") }),
]);

/* ══════════════════════════════════════════════════════════════════════
 * DESIGN SYSTEM — "cold-white instrument"
 *
 * A measuring-instrument aesthetic played on pure black:
 *   · everything is a hairline (0.6–1.4 px) or a micro-label
 *   · a 2.39:1 letterbox stage inside the 16:9 canvas
 *   · the detail is WHITE on BLACK; the only hue is one ice-blue
 *     "active" hairline, never a glow
 *   · ink appears as filaments: a monoline curl field, not a wash
 *   · motion is ruled and lateral (rules sweep, ticks travel), not dust
 * ══════════════════════════════════════════════════════════════════════ */

export const VOID = "#000000";
export const COLD = "#f2f6f8";
export const STEEL = "#c6d2d9";
export const ASH = "#7b8b95";
export const IRON = "#39464f";
export const BLUE = "#8ed0ee";

export const serif = "MoDiBody, serif";
export const brush = "InkTitle, MoDiBody, serif";
export const label =
  'ui-monospace, "Cascadia Mono", Consolas, "Segoe UI", monospace';

/** 2.39:1 letterbox stage inside the 1920×1080 canvas. */
export const STAGE = { x: 0, y: 138, w: 1920, h: 804 };
export const STAGE_CENTER: [number, number] = [960, 138 + 804 / 2];

export const clamp01 = (x: number) => (x < 0 ? 0 : x > 1 ? 1 : x);
/** Critically-damped ease: the film never overshoots or bounces. */
export const damp = (x: number) => {
  const c = clamp01(x);
  return 1 - Math.pow(1 - c, 4);
};
export const ramp = (x: number) => {
  const c = clamp01(x);
  return c * c * (3 - 2 * c);
};
export const span = (frame: number, a: number, b: number) =>
  clamp01((frame - a) / (b - a));

/** Deterministic hash — the only source of "randomness" in the film. */
export const hash = (n: number) => {
  const s = Math.sin(n * 12.9898 + 78.233) * 43758.5453;
  return s - Math.floor(s);
};

/* ── INSTRUMENT CHROME ─────────────────────────────────────────────── */

export const Stage: React.FC<{ children: React.ReactNode }> = ({
  children,
}) => (
  <svg
    width="1920"
    height="1080"
    viewBox="0 0 1920 1080"
    style={{ position: "absolute", inset: 0 }}
  >
    {children}
  </svg>
);

/** Hairline frame with crop-style corner brackets. */
export const Plate: React.FC<{
  x: number;
  y: number;
  w: number;
  h: number;
  opacity?: number;
  bracket?: number;
  dash?: boolean;
  color?: string;
  strokeWidth?: number;
}> = ({
  x,
  y,
  w,
  h,
  opacity = 1,
  bracket = 26,
  dash = false,
  color = IRON,
  strokeWidth = 0.8,
}) => (
  <g opacity={opacity}>
    <rect
      x={x}
      y={y}
      width={w}
      height={h}
      fill="none"
      stroke={color}
      strokeWidth={strokeWidth}
      strokeDasharray={dash ? "6 7" : undefined}
    />
    {bracket > 0 &&
      [
        [x, y, 1, 1],
        [x + w, y, -1, 1],
        [x, y + h, 1, -1],
        [x + w, y + h, -1, -1],
      ].map(([bx, by, sx, sy], i) => (
        <path
          key={i}
          d={`M ${bx + sx * bracket} ${by} H ${bx} V ${by + sy * bracket}`}
          fill="none"
          stroke={COLD}
          strokeWidth="1.2"
          opacity=".7"
        />
      ))}
  </g>
);

/** Ruled measurement line: graduated ticks along a rule. */
export const Ruler: React.FC<{
  x: number;
  y: number;
  w: number;
  ticks?: number;
  major?: number;
  color?: string;
  opacity?: number;
}> = ({ x, y, w, ticks = 40, major = 5, color = IRON, opacity = 0.6 }) => (
  <g opacity={opacity}>
    <path d={`M ${x} ${y} H ${x + w}`} stroke={color} strokeWidth="0.7" />
    {Array.from({ length: ticks + 1 }, (_, i) => {
      const isMajor = i % major === 0;
      return (
        <path
          key={i}
          d={`M ${x + (i / ticks) * w} ${y} V ${y + (isMajor ? 9 : 4)}`}
          stroke={isMajor ? STEEL : color}
          strokeWidth={isMajor ? 0.9 : 0.6}
          opacity={isMajor ? 0.75 : 0.5}
        />
      );
    })}
  </g>
);

/** A bank of parallel filaments: the film's connective tissue. */
export const Lattice: React.FC<{
  x: number;
  y: number;
  w: number;
  h: number;
  time: number;
  lines?: number;
  progress?: number;
  opacity?: number;
  amplitude?: number;
  accentEvery?: number;
}> = ({
  x,
  y,
  w,
  h,
  time,
  lines = 15,
  progress = 1,
  opacity = 1,
  amplitude = 0.16,
  accentEvery = 5,
}) => {
  const reach = damp(progress);
  return (
    <g opacity={opacity}>
      {Array.from({ length: lines }, (_, i) => {
        const u = lines === 1 ? 0.5 : i / (lines - 1);
        const mid = (u - 0.5) * 2;
        const d = Array.from({ length: 56 }, (_, k) => {
          const t = k / 55;
          const xAt = x + w * t * reach;
          const bows =
            Math.sin(Math.PI * t) *
            (mid * h * 0.5 +
              Math.sin(t * 7.1 + time * 0.55 + i * 0.42) * h * amplitude);
          return `${k ? "L" : "M"}${xAt.toFixed(1)},${(y + bows).toFixed(2)}`;
        }).join(" ");
        const accent = i % accentEvery === 0;
        return (
          <path
            key={i}
            d={d}
            fill="none"
            stroke={accent ? BLUE : COLD}
            strokeWidth={accent ? 1 : 0.7}
            opacity={accent ? 0.34 : 0.09 + (1 - Math.abs(mid)) * 0.12}
          />
        );
      })}
    </g>
  );
};

/** Data ticks travelling along a rule. Rectangles, not dust. */
export const TickStream: React.FC<{
  x: number;
  y: number;
  w: number;
  time: number;
  count?: number;
  progress?: number;
  spread?: number;
  speed?: number;
  opacity?: number;
  reversed?: boolean;
}> = ({
  x,
  y,
  w,
  time,
  count = 48,
  progress = 1,
  spread = 34,
  speed = 0.17,
  opacity = 1,
  reversed = false,
}) => {
  const reach = damp(progress);
  return (
    <g opacity={opacity * reach}>
      {Array.from({ length: count }, (_, i) => {
        let u = (hash(i + 3) + time * (speed + hash(i + 11) * 0.1)) % 1;
        if (reversed) u = 1 - u;
        const xAt = x + w * u * reach;
        const dy = (hash(i + 23) - 0.5) * spread;
        return (
          <rect
            key={i}
            x={xAt}
            y={y + dy}
            width={2 + hash(i + 31) * 5}
            height={1.4}
            fill={i % 7 === 0 ? BLUE : COLD}
            opacity={0.25 + hash(i + 41) * 0.6}
          />
        );
      })}
    </g>
  );
};

/* ── INK: a monoline curl field ────────────────────────────────────── */

const KNOT_N = 460;
const KNOT_STEP = 0.09;

type Pt = [number, number];
const knotCache = new Map<string, Pt[]>();

/**
 * Trace one ink filament through a fixed divergence-free curl field.
 * The closest pair of streamlines in this field is ~0.017 field units
 * apart, so 460 points never collide onto the same pixel. The field never
 * changes, so a filament is a pure function of its seed: deterministic and
 * safe to cache across the whole render.
 */
export const knotPoints = (s: number): Pt[] => {
  const key = s.toFixed(5);
  const hit = knotCache.get(key);
  if (hit) return hit;
  let x = (hash(s * 1.7) - 0.5) * 0.46;
  let y = (hash(s * 3.1 + 9) - 0.5) * 0.46;
  const pts: Pt[] = [];
  for (let i = 0; i < KNOT_N; i++) {
    pts.push([x, y]);
    const a =
      Math.sin(y * 2.3 + s * 1.7) +
      Math.sin(x * 1.1 - y * 0.7) +
      Math.sin(s * 0.9) * 0.6;
    const b =
      Math.sin(x * 2.1 - s * 1.3) -
      Math.sin(y * 1.3 + x * 0.6) +
      Math.sin(s * 1.9) * 0.5;
    x += b * KNOT_STEP;
    y -= a * KNOT_STEP;
  }
  knotCache.set(key, pts);
  return pts;
};

/**
 * One ink filament as a monoline polyline. `lead` sends ink travelling
 * along the line; `fade` erases it from the tail.
 */
export const Filament: React.FC<{
  seed: number;
  cx: number;
  cy: number;
  scale: number;
  time: number;
  lead?: number;
  fade?: number;
  opacity?: number;
  accent?: boolean;
  width?: number;
}> = ({
  seed: s,
  cx,
  cy,
  scale,
  time,
  lead = 1,
  fade = 1,
  opacity = 1,
  accent = false,
  width = 1,
}) => {
  const pts = knotPoints(s);
  const n = Math.max(2, Math.round(pts.length * clamp01(lead)));
  const breathe = 1 + 0.01 * Math.sin(time * 0.55);
  const d = Array.from({ length: n }, (_, i) => {
    const [px, py] = pts[i];
    return `${i ? "L" : "M"}${(cx + px * scale * breathe).toFixed(1)},${(
      cy +
      py * scale * breathe
    ).toFixed(1)}`;
  }).join(" ");
  return (
    <path
      d={d}
      fill="none"
      stroke={accent ? BLUE : COLD}
      strokeWidth={width}
      strokeLinecap="round"
      opacity={opacity * clamp01(fade)}
    />
  );
};

/** A rosette of ink filaments: the node and the brand mark. */
export const Knot: React.FC<{
  cx: number;
  cy: number;
  scale: number;
  time: number;
  count?: number;
  lead?: number;
  opacity?: number;
  width?: number;
  spread?: number;
}> = ({
  cx,
  cy,
  scale,
  time,
  count = 26,
  lead = 1,
  opacity = 1,
  width = 1,
  spread = 1,
}) => (
  <g opacity={opacity}>
    {Array.from({ length: count }, (_, i) => (
      <Filament
        key={i}
        seed={i * 1.771 + 0.37}
        cx={cx}
        cy={cy}
        scale={scale * spread}
        time={time}
        lead={lead}
        opacity={0.16 + (1 - Math.abs(i / count - 0.5) * 1.5) * 0.44}
        accent={i % 9 === 0}
        width={i % 9 === 0 ? width * 1.25 : width}
      />
    ))}
  </g>
);

/* ── DEVICE AS INSTRUMENT ──────────────────────────────────────────── */

export type DeviceKind = "phone" | "desktop";

export const Instrument: React.FC<{
  kind: DeviceKind;
  cx: number;
  cy: number;
  time: number;
  scale?: number;
  /** 0 = dormant outline, 1 = live (scanning, ticks running). */
  live?: number;
  tag?: string;
  dim?: number;
}> = ({ kind, cx, cy, time, scale = 1, live = 0, tag, dim = 1 }) => {
  const w = kind === "phone" ? 168 : 424;
  const h = kind === "phone" ? 336 : 258;
  const x = cx - w / 2;
  const y = cy - h / 2;
  const scanY = y + h * ((time * 0.26) % 1);
  return (
    <g
      transform={`translate(${cx} ${cy}) scale(${scale}) translate(${-cx} ${-cy})`}
    >
      <g opacity={0.62 + dim * 0.38}>
        <rect
          x={x}
          y={y}
          width={w}
          height={h}
          fill="none"
          stroke="#4e5f6b"
          strokeWidth="1"
        />
        <rect
          x={x + 7}
          y={y + 7}
          width={w - 14}
          height={h - 14}
          fill="none"
          stroke="#2c3841"
          strokeWidth="0.7"
        />
        <Plate
          x={x}
          y={y}
          w={w}
          h={h}
          bracket={18}
          color="none"
          opacity={0.9}
        />
        {/* Ruled interior: the device is a measuring face. */}
        {Array.from({ length: 7 }, (_, i) => (
          <path
            key={i}
            d={`M ${x + 18} ${y + h - 26 - i * 13} H ${x + w - 18}`}
            stroke="#3f4d57"
            strokeWidth="0.6"
            opacity={0.62 - i * 0.055}
          />
        ))}
        {/* Status hairline: ice blue only when live. */}
        <path
          d={`M ${x + 18} ${y + 20} H ${x + 44}`}
          stroke={BLUE}
          strokeWidth="1.2"
          opacity={0.25 + live * 0.75}
        />
        <text
          x={x + w - 18}
          y={y + 24}
          textAnchor="end"
          fill={live > 0.4 ? BLUE : ASH}
          fontFamily={label}
          fontSize="11"
          letterSpacing="1.6"
          opacity={0.55 + live * 0.45}
        >
          {live > 0.4 ? "ACTIVE" : "IDLE"}
        </text>
        <path
          d={`M ${x + 7} ${scanY} H ${x + w - 7}`}
          stroke={COLD}
          strokeWidth="0.8"
          opacity={live * 0.4}
        />
        {tag && (
          <text
            x={cx}
            y={y + h + 34}
            textAnchor="middle"
            fill={ASH}
            fontFamily={label}
            fontSize="14"
            letterSpacing="3.4"
          >
            {tag}
          </text>
        )}
      </g>
    </g>
  );
};

/* ── REAL PRODUCT SURFACE ──────────────────────────────────────────── */

export const Screen: React.FC<{
  id: string;
  src: string;
  x: number;
  y: number;
  w: number;
  h: number;
  time: number;
  opacity?: number;
  radius?: number;
  /** Source-pixel crop, for showing one region of a tall screenshot. */
  crop?: { x: number; y: number; w: number; h: number };
  caption?: string;
  bracket?: boolean;
}> = ({
  id,
  src,
  x,
  y,
  w,
  h,
  time,
  opacity = 1,
  radius = 2,
  crop,
  caption,
  bracket = true,
}) => {
  const clipId = `scr-${id}`;
  const image = (
    <image
      href={src}
      x={-w / 2}
      y={-h / 2}
      width={w}
      height={h}
      preserveAspectRatio="xMidYMid slice"
    />
  );
  return (
    <g opacity={opacity} transform={`translate(${x} ${y})`}>
      <clipPath id={clipId}>
        <rect x={-w / 2} y={-h / 2} width={w} height={h} rx={radius} />
      </clipPath>
      <g clipPath={`url(#${clipId})`}>
        {crop ? (
          <svg
            x={-w / 2}
            y={-h / 2}
            width={w}
            height={h}
            viewBox={`${crop.x} ${crop.y} ${crop.w} ${crop.h}`}
            preserveAspectRatio="xMidYMid slice"
          >
            {image}
          </svg>
        ) : (
          image
        )}
        {/* One measurement scan line crossing the live surface. */}
        <rect
          x={-w / 2}
          y={-h / 2 + ((time * 0.19) % 1) * h}
          width={w}
          height={1.2}
          fill={BLUE}
          opacity="0.14"
        />
      </g>
      {bracket && (
        <Plate x={-w / 2} y={-h / 2} w={w} h={h} bracket={22} color={IRON} />
      )}
      {caption && (
        <text
          x="0"
          y={h / 2 + 32}
          textAnchor="middle"
          fill={ASH}
          fontFamily={label}
          fontSize="13"
          letterSpacing="2.4"
        >
          {caption}
        </text>
      )}
    </g>
  );
};

/* ── TYPOGRAPHY ────────────────────────────────────────────────────── */

/** Micro instrument label: the film's connective text voice. */
export const Micro: React.FC<{
  x: number;
  y: number;
  text: string;
  anchor?: "start" | "middle" | "end";
  color?: string;
  size?: number;
  opacity?: number;
  tracking?: number;
}> = ({
  x,
  y,
  text,
  anchor = "start",
  color = ASH,
  size = 13,
  opacity = 1,
  tracking = 3,
}) => (
  <text
    x={x}
    y={y}
    textAnchor={anchor}
    fill={color}
    fontFamily={label}
    fontSize={size}
    letterSpacing={tracking}
    opacity={opacity}
  >
    {text}
  </text>
);

/** The act header: index rule + eyebrow + large Chinese statement. */
export const Header: React.FC<{
  index: string;
  eyebrow: string;
  title: string;
  at?: number;
  size?: number;
}> = ({ index, eyebrow, title, at = 0, size = 88 }) => {
  const f = useCurrentFrame() - at;
  const inn = ramp(f / 26);
  return (
    <g opacity={inn}>
      <path
        d={`M 96 ${STAGE.y + 62} H ${96 + 210 * inn}`}
        stroke={COLD}
        strokeWidth="1.2"
        opacity=".55"
      />
      <Micro x={96} y={STAGE.y + 46} text={index} color={BLUE} size={12} />
      <Micro
        x={96 + 224}
        y={STAGE.y + 46}
        text={eyebrow}
        color={ASH}
        size={12}
      />
      <text
        x={96}
        y={STAGE.y + 62 + size * 1.04}
        fill={COLD}
        fontFamily={brush}
        fontSize={size}
        letterSpacing="1"
      >
        {title}
      </text>
    </g>
  );
};

/* ── ACT BASE ──────────────────────────────────────────────────────── */

/**
 * Act container.
 *
 * Acts are cut hard against each other — no fade on the edges. A fade-in
 * that starts at 0 and a fade-out that ends at 0 leave exactly one fully
 * black frame at the cut, which is a visible flash in the finished film.
 * Only the very first and very last frames of the whole film are faded,
 * and that is handled in the timeline, not here.
 */
export const Act: React.FC<{ children: React.ReactNode }> = ({ children }) => (
  <AbsoluteFill>{children}</AbsoluteFill>
);

/** Fixed instrument chrome: chapter mark, timecode, frame counter.
 *
 * Drawn from the first frame of every act at a reduced opacity, then brought
 * up. Without this, each act opens on an almost empty frame and the cut
 * reads as a dip to black. */
export const Chrome: React.FC<{
  time: number;
  chapter: string;
  intro?: number;
}> = ({ time, chapter, intro = 0 }) => {
  const f = useCurrentFrame();
  const base = 0.55 + 0.45 * intro;
  return (
    <g opacity={base}>
      <path
        d={`M 96 ${STAGE.y - 34} H 1824`}
        stroke={IRON}
        strokeWidth="0.6"
        opacity=".5"
      />
      <Micro
        x={96}
        y={STAGE.y - 44}
        text="MODI CONNECT"
        color={STEEL}
        opacity={0.75}
        tracking={4}
      />
      <Micro
        x={960}
        y={STAGE.y - 44}
        text={chapter}
        anchor="middle"
        color={ASH}
        tracking={5}
      />
      <Micro
        x={1824}
        y={STAGE.y - 44}
        text={`${time.toFixed(2)} / 45.00   F${String(f).padStart(4, "0")}`}
        anchor="end"
        color={IRON}
        tracking={2}
      />
      <path
        d={`M 96 ${STAGE.y + STAGE.h + 34} H 1824`}
        stroke={IRON}
        strokeWidth="0.6"
        opacity=".5"
      />
      <Micro
        x={96}
        y={STAGE.y + STAGE.h + 56}
        text="墨堤互联 · 跨设备音频互联"
        color={ASH}
        tracking={4}
        opacity={0.8}
      />
      <Micro
        x={1824}
        y={STAGE.y + STAGE.h + 56}
        text="1920×1080 · 30P · 2.39:1"
        anchor="end"
        color={IRON}
        tracking={2}
      />
    </g>
  );
};

/** A one-line disclosure printed inside the stage, bottom-left. */
export const Notice: React.FC<{
  text: string;
  at?: number;
  accent?: boolean;
  color?: string;
}> = ({ text, at = 0, accent = false, color }) => {
  const f = useCurrentFrame() - at;
  const inn = ramp(f / 22);
  return (
    <g opacity={inn}>
      <path
        d={`M 96 ${STAGE.y + STAGE.h - 44} H ${96 + 20 * inn}`}
        stroke={accent ? BLUE : IRON}
        strokeWidth="1"
      />
      <text
        x={128}
        y={STAGE.y + STAGE.h - 38}
        fill={color ?? (accent ? BLUE : ASH)}
        fontFamily={serif}
        fontSize="19"
        letterSpacing="1.6"
        opacity={accent ? 0.95 : 0.85}
      >
        {text}
      </text>
    </g>
  );
};

export { staticFile, interpolate };
