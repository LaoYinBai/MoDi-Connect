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
export const WHITE = "#edf3f5";
export const BLUE = "#9bd9f1";
export const serif = "MoDiBody, serif";
export const titleFont = "InkTitle, MoDiBody, serif";
export const sans = "Segoe UI, MoDiBody, sans-serif";
export const clamp = (x: number) => Math.max(0, Math.min(1, x));
export const smooth = (x: number) => {
  const c = clamp(x);
  return c * c * (3 - 2 * c);
};
export const seed = (i: number) => {
  const n = Math.sin(i * 127.1 + 311.7) * 43758.5453123;
  return n - Math.floor(n);
};
export const fade = (frame: number, duration: number) =>
  smooth(frame / 22) * (1 - smooth((frame - duration + 18) / 18));

export const Atmosphere: React.FC<{ time: number; bright?: number }> = ({
  time,
  bright = 1,
}) => (
  <AbsoluteFill style={{ background: "#030609", overflow: "hidden" }}>
    <div
      style={{
        position: "absolute",
        inset: 0,
        background:
          "radial-gradient(ellipse at 52% 64%, #111c25 0%, #070c11 38%, #030609 75%)",
        opacity: bright,
      }}
    />
    <svg
      width="1920"
      height="1080"
      viewBox="0 0 1920 1080"
      style={{ position: "absolute" }}
    >
      {Array.from({ length: 94 }, (_, i) => {
        const x = seed(i + 20) * 1920 + Math.sin(time * 0.11 + i) * 13;
        const y = seed(i + 150) * 1080 + Math.cos(time * 0.13 + i) * 16;
        return (
          <circle
            key={i}
            cx={x}
            cy={y}
            r={i % 7 === 0 ? 1.3 : 0.65}
            fill={WHITE}
            opacity={(0.1 + seed(i + 36) * 0.25) * bright}
          />
        );
      })}
      <ellipse
        cx="960"
        cy="898"
        rx="690"
        ry="72"
        fill="none"
        stroke="#bccbd5"
        opacity=".045"
      />
      <path
        d="M 100 900 H 1820"
        stroke="#a8c4d2"
        strokeWidth=".6"
        opacity=".055"
      />
    </svg>
  </AbsoluteFill>
);

export const Caption: React.FC<{
  eyebrow: string;
  title: string;
  subtitle?: string;
  at?: number;
}> = ({ eyebrow, title, subtitle, at = 0 }) => {
  const f = useCurrentFrame() - at;
  return (
    <div
      style={{
        position: "absolute",
        top: 104,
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
          fontSize: 24,
          letterSpacing: 7,
          color: BLUE,
          marginBottom: 26,
        }}
      >
        {eyebrow}
      </div>
      <div
        style={{
          fontFamily: titleFont,
          fontSize: 112,
          lineHeight: 1.18,
          letterSpacing: 3,
        }}
      >
        {title}
      </div>
      {subtitle && (
        <div
          style={{
            fontFamily: serif,
            fontSize: 36,
            color: "#a1afb9",
            marginTop: 24,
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
}> = ({ x, y, width, time, amplitude = 35, opacity = 1 }) => {
  const points = Array.from({ length: 151 }, (_, i) => {
    const u = i / 150;
    const a = Math.pow(Math.sin(Math.PI * u), 1.5);
    return `${x + width * u},${y + Math.sin(u * 38 - time * 6) * amplitude * a * (0.62 + 0.38 * Math.sin(u * 9 + time * 2))}`;
  }).join(" ");
  return (
    <g opacity={opacity}>
      <polyline
        points={points}
        fill="none"
        stroke={BLUE}
        strokeWidth="8"
        opacity=".075"
      />
      <polyline points={points} fill="none" stroke={WHITE} strokeWidth="1.7" />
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
}> = ({ kind, x, y, scale = 1, time, active = 0, label }) => {
  const w = kind === "phone" ? 190 : 440;
  const h = kind === "phone" ? 345 : 264;
  return (
    <g
      transform={`translate(${x} ${y + Math.sin(time * 0.8) * 5}) scale(${scale})`}
    >
      <ellipse
        cx="0"
        cy={h / 2 + 43}
        rx={w * 0.6}
        ry="13"
        fill={BLUE}
        opacity=".035"
      />
      <rect
        x={-w / 2 + 6}
        y={-h / 2 + 8}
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
        stroke="#9eaeb7"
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
          <rect
            x="-24"
            y={-h / 2 + 19}
            width="48"
            height="5"
            rx="3"
            fill="#71818c"
          />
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
          <path
            d={`M -76 ${h / 2 + 37} H 76`}
            stroke="#c3cdd2"
            strokeWidth="2"
          />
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
      {active > 0 && (
        <Wave
          x={-w * 0.35}
          y={12}
          width={w * 0.7}
          time={time}
          amplitude={kind === "phone" ? 28 : 40}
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

export const InkStream: React.FC<{
  time: number;
  from?: [number, number];
  to?: [number, number];
  strength?: number;
  spread?: number;
  reverse?: boolean;
}> = ({
  time,
  from = [530, 570],
  to = [1310, 570],
  strength = 1,
  spread = 1,
  reverse = false,
}) => {
  const xAt = (u: number) => from[0] + (to[0] - from[0]) * u;
  const mid = (u: number) =>
    from[1] +
    (to[1] - from[1]) * u +
    Math.sin(u * Math.PI * 2 + time * 0.7) *
      38 *
      Math.sin(Math.PI * u) *
      spread;
  return (
    <g opacity={strength}>
      {Array.from({ length: 34 }, (_, j) => {
        const offset = (j - 16.5) * 2.5;
        const d = Array.from({ length: 61 }, (_, i) => {
          const u = i / 60;
          return `${i === 0 ? "M" : "L"}${xAt(u).toFixed(2)},${(mid(u) + Math.sin(Math.PI * u) * (offset + Math.sin(u * 12 + time * 0.8 + j * 0.24) * 17) * spread).toFixed(2)}`;
        }).join(" ");
        return (
          <path
            key={j}
            d={d}
            fill="none"
            stroke={j % 8 === 0 ? BLUE : WHITE}
            strokeWidth={j % 7 === 0 ? 2.2 : 0.7}
            opacity={0.035 + (1 - Math.abs(j - 16.5) / 17) * 0.12}
          />
        );
      })}
      {Array.from({ length: 230 }, (_, i) => {
        let u = (seed(i + 512) + time * (0.09 + seed(i + 22) * 0.075)) % 1;
        if (reverse) u = 1 - u;
        const width = Math.sin(Math.PI * u) * spread;
        const y =
          mid(u) +
          (seed(i + 712) - 0.5) * 120 * width +
          Math.sin(time * 1.4 + i) * 6;
        const alpha = 0.18 + seed(i + 821) * 0.64;
        return (
          <g key={i} opacity={alpha}>
            <line
              x1={xAt(u) - 3 - seed(i) * 10}
              x2={xAt(u)}
              y1={y}
              y2={y}
              stroke={i % 8 === 0 ? BLUE : WHITE}
              strokeWidth={seed(i + 73) * 1.4 + 0.4}
            />
            {i % 9 === 0 && <circle cx={xAt(u)} cy={y} r="2" fill={BLUE} />}
          </g>
        );
      })}
    </g>
  );
};

export const Footer: React.FC<{ text: string; accent?: boolean }> = ({
  text,
  accent = false,
}) => (
  <div
    style={{
      position: "absolute",
      left: 128,
      bottom: 78,
      color: accent ? BLUE : "#82929f",
      fontFamily: serif,
      fontSize: 27,
      letterSpacing: 2,
    }}
  >
    {text}
  </div>
);

export const InkBloom: React.FC<{
  time: number;
  x?: number;
  y?: number;
  size?: number;
  strength?: number;
}> = ({ time, x = 960, y = 650, size = 310, strength = 1 }) => (
  <g opacity={strength}>
    {Array.from({ length: 20 }, (_, layer) => {
      const d =
        Array.from({ length: 97 }, (_, i) => {
          const a = (i / 96) * Math.PI * 2;
          const r =
            size *
            (0.5 + layer / 36) *
            (1 +
              0.12 * Math.sin(a * 5 + time * 0.45 + layer * 0.13) +
              0.06 * Math.sin(a * 11 - time * 0.25));
          return `${i === 0 ? "M" : "L"}${(x + Math.cos(a) * r).toFixed(2)},${(y + Math.sin(a) * r * 0.48).toFixed(2)}`;
        }).join(" ") + " Z";
      return (
        <path
          key={layer}
          d={d}
          fill={layer % 4 === 0 ? "#9cbdcb" : "#b6bfc2"}
          opacity={0.005 + (20 - layer) * 0.00035}
          stroke="#d1dce1"
          strokeWidth=".4"
          strokeOpacity=".1"
        />
      );
    })}
  </g>
);

export const Scene: React.FC<{ children: React.ReactNode }> = ({
  children,
}) => {
  const f = useCurrentFrame();
  const { durationInFrames } = useVideoConfig();
  return (
    <AbsoluteFill
      style={{
        color: WHITE,
        fontFamily: serif,
        opacity: fade(f, durationInFrames),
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
