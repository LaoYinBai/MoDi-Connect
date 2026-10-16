import React from "react";
import { staticFile, useCurrentFrame, useVideoConfig } from "remotion";
import {
  Act,
  ASH,
  BLUE,
  Chrome,
  COLD,
  damp,
  hash,
  Instrument,
  IRON,
  Lattice,
  Micro,
  ramp,
  Ruler,
  Screen,
  STAGE,
  Stage,
  STEEL,
} from "../system";

/* ACT III — 声音自由流动 · 13–23s
 *
 * The waveform is drawn as measurement, not as a filled shape: a bank of
 * hairline columns sampled from a deterministic wave. It leaves the phone
 * as ticks, crosses the gap, and re-forms on the desktop. Then the camera
 * commits and the real Windows surface takes the lower half of the frame,
 * so the claim is anchored to shipped software and not to an illustration.
 */

const BASE = 728;
const PHONE = 620;
const DESK = 1500;
const WAVE_Y = 590;
const WAVE_W = 400;
const TAU = Math.PI * 2;

/** Sampled amplitude of the travelling wave, identical at both ends. */
const sample = (u: number, t: number) =>
  Math.sin(u * 26 - t * 5.4) * 0.62 +
  Math.sin(u * 9.5 + t * 2.1) * 0.3 +
  Math.sin(u * 47 - t * 7.7) * 0.08;

const Waveform: React.FC<{
  x: number;
  y: number;
  w: number;
  h: number;
  t: number;
  opacity?: number;
}> = ({ x, y, w, h, t, opacity = 1 }) => {
  const n = 34;
  const d = Array.from({ length: n }, (_, i) => {
    const u = i / (n - 1);
    const a = Math.abs(sample(u, t)) * h * (0.35 + 0.65 * Math.sin(Math.PI * u));
    return `M ${(x + u * w).toFixed(1)} ${(y - a).toFixed(1)} V ${(y + a).toFixed(1)}`;
  }).join(" ");
  return (
    <g opacity={opacity}>
      <path d={`M ${x} ${y} H ${x + w}`} stroke={IRON} strokeWidth="0.7" />
      <path d={d} stroke={COLD} strokeWidth="1" opacity=".8" />
      <path
        d={d}
        stroke={BLUE}
        strokeWidth="1"
        opacity=".28"
        transform={`translate(0 ${3 + Math.sin(t * 3.4) * 2})`}
      />
    </g>
  );
};

export const AudioJourney: React.FC = () => {
  const f = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = f / fps;

  const srcA = x0(PHONE);
  const dstA = x0(DESK);
  const depart = ramp((t - 0.6) / 1.5);
  const arrive = ramp((t - 2.6) / 1.5);
  // Phase B: the real surface takes the lower half.
  const plate = ramp((t - 5.4) / 1.5);
  const copyOut = 1 - ramp((t - 5.0) / 1.0);

  return (
    <Act>
      <Stage>
        <Chrome time={t} chapter="ACT III · 声音" intro={ramp(t / 1.5)} />
        <Ruler x={150} y={BASE} w={1620} ticks={54} major={6} opacity={0.42} />

        {/* Source waveform, then the travelling ticks, then the rebuilt one. */}
        <Waveform
          x={srcA - WAVE_W / 2}
          y={WAVE_Y}
          w={WAVE_W}
          h={62}
          t={t}
          opacity={ramp(t / 1.0) * (1 - depart * 0.7)}
        />
        <Waveform
          x={dstA - WAVE_W / 2}
          y={WAVE_Y}
          w={WAVE_W}
          h={62}
          t={t + 0.4}
          opacity={arrive}
        />

        <Lattice
          x={srcA + 40}
          y={WAVE_Y}
          w={dstA - srcA - 80}
          h={54}
          time={t}
          lines={11}
          progress={damp((t - 0.4) / 1.6)}
          opacity={0.9}
          amplitude={0.24}
          accentEvery={5}
        />
        {/* Ticks leaving the phone. */}
        <g opacity={1 - arrive * 0.85}>
          {Array.from({ length: 46 }, (_, i) => {
            const u = (hash(i + 3) + t * (0.2 + hash(i + 11) * 0.12)) % 1;
            const x = srcA + (dstA - srcA) * u * depart;
            const a =
              Math.abs(sample(hash(i + 23), t)) * 34 * (0.3 + Math.sin(Math.PI * u));
            return (
              <rect
                key={i}
                x={x}
                y={WAVE_Y - a}
                width={1.6 + hash(i + 31) * 3}
                height={a * 2}
                fill={i % 8 === 0 ? BLUE : COLD}
                opacity={(0.14 + hash(i + 41) * 0.46) * depart}
              />
            );
          })}
        </g>
        {/* Ticks arriving at the desktop. */}
        <g opacity={arrive * 0.9}>
          {Array.from({ length: 46 }, (_, i) => {
            const u = (hash(i + 3) + t * (0.2 + hash(i + 11) * 0.12)) % 1;
            const x = dstA - (dstA - srcA) * (1 - u) * arrive;
            const a =
              Math.abs(sample(hash(i + 23), t)) * 34 * (0.3 + Math.sin(Math.PI * u));
            return (
              <rect
                key={i}
                x={x}
                y={WAVE_Y - a}
                width={1.6 + hash(i + 31) * 3}
                height={a * 2}
                fill={i % 8 === 0 ? BLUE : COLD}
                opacity={0.16 + hash(i + 41) * 0.44}
              />
            );
          })}
        </g>

        <Instrument
          kind="phone"
          cx={PHONE}
          cy={BASE - 168}
          time={t}
          live={damp(t / 1.2)}
          tag="ANDROID · 采集"
          dim={1 - plate * 0.62}
        />
        <Instrument
          kind="desktop"
          cx={DESK}
          cy={BASE - 129}
          time={t}
          live={damp((t - 2.4) / 1.4)}
          tag="WINDOWS · 接收"
          dim={1 - plate * 0.62}
        />

        {/* The real surface, framed like the rest of the instruments. */}
        <Screen
          id="win"
          src={staticFile("ui-windows.png")}
          x={1010}
          y={740}
          w={1010}
          h={568}
          time={t}
          opacity={plate}
          caption="WINDOWS 端真实界面 · 声音正在过桥"
        />

        <g opacity={copyOut}>
          <path
            d={`M 128 ${STAGE.y + 86} H ${128 + 40 * ramp(t / 1.2)}`}
            stroke={BLUE}
            strokeWidth="1.2"
          />
          <Micro
            x={128}
            y={STAGE.y + 120}
            text="13 — 23 SEC"
            color={ASH}
            size={12}
            tracking={4}
            opacity={ramp(t / 1.2)}
          />
          <g opacity={ramp((t - 0.4) / 1.1)}>
            <text
              x={128}
              y={STAGE.y + 258}
              fill={COLD}
              fontFamily="InkTitle, MoDiBody, serif"
              fontSize="88"
              letterSpacing="1"
            >
              声音，自由流动。
            </text>
            <text
              x={128}
              y={STAGE.y + 350}
              fill={STEEL}
              fontFamily="InkTitle, MoDiBody, serif"
              fontSize="46"
              letterSpacing="1"
              opacity={ramp((t - 1.4) / 1.1)}
            >
              手机里的声音，在电脑上继续。
            </text>
          </g>
        </g>
      </Stage>
    </Act>
  );
};

/** Left edge of the waveform anchored to an instrument's centre. */
function x0(cx: number) {
  return cx;
}

export { TAU };
