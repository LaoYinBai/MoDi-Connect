import React from "react";
import { staticFile, useCurrentFrame, useVideoConfig } from "remotion";
import {
  Act,
  BLUE,
  Chrome,
  COLD,
  damp,
  hash,
  IRON,
  Micro,
  ramp,
  Ruler,
  Screen,
  STAGE,
  Stage,
  STEEL,
} from "../system";

/* ACT IV — 信息无缝抵达 · 23–31s
 *
 * HONESTY BOUNDARY. Cross-device clipboard has no shipped implementation:
 * the Windows side only writes text to the local OS clipboard, and Android
 * has no production clipboard code at all. This act is therefore staged as
 * a labelled concept from the first frame to the last — dashed measurement
 * frame, CONCEPT eyebrow, fixed disclosure — and it moves text only. No
 * images, no files, no "any type" claim.
 *
 * Layout: the card and the real Android surface sit together on the right,
 * so the payload has one uninterrupted run to travel across the frame.
 */

const CARD_W = 340;
const CARD_H = 170;
const CARD: [number, number] = [1514, 690];
const SRC: [number, number] = [1180, 690];
const DST: [number, number] = [1360, 690];
const TAU = Math.PI * 2;

/** Focus X of the travelling payload at the current travel value. */
const focusAt = (travel: number) =>
  CARD[0] +
  (SRC[0] - CARD[0]) * travel -
  (DST[0] - SRC[0]) * Math.max(0, (travel - 0.3) / 0.7);

const Card: React.FC<{
  cx: number;
  cy: number;
  time: number;
  opacity?: number;
}> = ({ cx, cy, time, opacity = 1 }) => (
  <g opacity={opacity} transform={`translate(${cx} ${cy})`}>
    <rect
      x={-CARD_W / 2}
      y={-CARD_H / 2}
      width={CARD_W}
      height={CARD_H}
      fill="#05080a"
      stroke={IRON}
      strokeWidth="0.9"
    />
    {/* Text representation only: ruled lines, never glyphs. */}
    <path
      d={`M ${-CARD_W / 2 + 28} ${-CARD_H / 2 + 46} H ${CARD_W / 2 - 78}`}
      stroke={COLD}
      strokeWidth="1.5"
      opacity=".9"
    />
    {[0, 1, 2].map((i) => (
      <path
        key={i}
        d={`M ${-CARD_W / 2 + 28} ${-CARD_H / 2 + 76 + i * 22} H ${
          CARD_W / 2 - 28 - [58, 126, 88][i]
        }`}
        stroke={STEEL}
        strokeWidth="1"
        opacity=".4"
      />
    ))}
    <path
      d={`M ${-CARD_W / 2 + 28} ${-CARD_H / 2 + 26} H ${-CARD_W / 2 + 78}`}
      stroke={BLUE}
      strokeWidth="1.5"
    />
    <Micro
      x={CARD_W / 2 - 24}
      y={-CARD_H / 2 + 30}
      text="TEXT"
      anchor="end"
      color={BLUE}
      size={10}
      tracking={3}
      opacity={0.75}
    />
    <Micro
      x={-CARD_W / 2 + 28}
      y={CARD_H / 2 - 18}
      text={`0x${((time * 7) % 255).toFixed(0).padStart(2, "0")} · UTF-8`}
      color={IRON}
      size={10}
      tracking={2}
    />
  </g>
);

export const Information: React.FC = () => {
  const f = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = f / fps;

  const travel = damp((t - 1.3) / 3.2);
  const cloud = Math.sin(travel * Math.PI);
  const panel = ramp((t - 4.9) / 1.4);
  const focus = focusAt(travel);

  return (
    <Act>
      <Stage>
        <Chrome time={t} chapter="ACT IV · 信息" intro={ramp(t / 1.5)} />
        <Ruler x={300} y={830} w={1400} ticks={48} major={6} opacity={0.3} />

        {/* Dashed measurement frame: the concept boundary, held all act. */}
        <rect
          x={72}
          y={STAGE.y + 42}
          width={1776}
          height={STAGE.h - 84}
          fill="none"
          stroke={BLUE}
          strokeWidth="1"
          strokeDasharray="7 9"
          opacity={0.26}
        />

        {/* The channel the text travels along. */}
        <g opacity={0.2 + cloud * 0.45}>
          {Array.from({ length: 5 }, (_, i) => (
            <path
              key={i}
              d={`M ${SRC[0]} ${SRC[1] + (i - 2) * 9} C ${SRC[0] - 160} ${
                SRC[1] + (i - 2) * 24 * (1 + cloud)
              }, ${DST[0] + 160} ${DST[1] - (i - 2) * 24 * (1 + cloud)}, ${
                DST[0]
              } ${DST[1] + (i - 2) * 9}`}
              fill="none"
              stroke={i === 2 ? BLUE : COLD}
              strokeWidth={i === 2 ? 0.9 : 0.6}
              opacity={i === 2 ? 0.4 : 0.14}
            />
          ))}
        </g>

        {/* The card: dissolves at the source, re-forms at the destination. */}
        <Card
          cx={CARD[0]}
          cy={CARD[1]}
          time={t}
          opacity={1 - ramp((travel - 0.02) / 0.34)}
        />
        <Card
          cx={CARD[0]}
          cy={CARD[1]}
          time={t + 0.5}
          opacity={ramp((travel - 0.66) / 0.34)}
        />

        {/* The payload in transit: square ticks only. */}
        {Array.from({ length: 260 }, (_, i) => {
          const u = hash(i + 31);
          const v = hash(i + 61);
          const x = focus + (u - 0.5) * 190 * (1 - cloud * 0.3);
          const y = 690 + (v - 0.5) * 120 + Math.sin(u * 12 + t * 1.8) * cloud * 58;
          return (
            <rect
              key={i}
              x={x}
              y={y}
              width={i % 11 === 0 ? 3.2 : 1.8}
              height={i % 11 === 0 ? 3.2 : 1.5}
              fill={i % 9 === 0 ? BLUE : COLD}
              opacity={cloud * (0.2 + hash(i + 91) * 0.62)}
            />
          );
        })}

        {/* Cross-hair on the travelling payload, so the eye has a subject. */}
        <g opacity={cloud}>
          <path
            d={`M ${focus - 22} 690 H ${focus - 7} M ${focus + 7} 690 H ${focus + 22}`}
            stroke={BLUE}
            strokeWidth="0.9"
            opacity=".65"
          />
          <path
            d={`M ${focus} 668 V 683 M ${focus} 697 V 712`}
            stroke={BLUE}
            strokeWidth="0.9"
            opacity=".65"
          />
        </g>

        {/* The real Android surface — pre-cropped to its pipeline cards, so
            the concept is shown on software that actually exists. */}
        <Screen
          id="android"
          src={staticFile("ui-android-cards.png")}
          x={1668}
          y={722}
          w={168}
          h={252}
          time={t}
          opacity={panel}
          caption="ANDROID 端真实界面"
        />

        <g>
          <path
            d={`M 128 ${STAGE.y + 86} H ${128 + 40 * ramp(t / 1.2)}`}
            stroke={BLUE}
            strokeWidth="1.2"
          />
          <Micro
            x={128}
            y={STAGE.y + 120}
            text="23 — 31 SEC"
            color={STEEL}
            size={12}
            tracking={4}
            opacity={ramp(t / 1.2)}
          />
          <g opacity={ramp((t - 0.4) / 1.1)}>
            <text
              x={128}
              y={STAGE.y + 286}
              fill={COLD}
              fontFamily="InkTitle, MoDiBody, serif"
              fontSize="76"
              letterSpacing="1"
            >
              灵感，无需重复。
            </text>
            <text
              x={128}
              y={STAGE.y + 356}
              fill={STEEL}
              fontFamily="InkTitle, MoDiBody, serif"
              fontSize="42"
              letterSpacing="1"
              opacity={ramp((t - 1.2) / 1.1)}
            >
              跨设备剪贴板
            </text>
            <Micro
              x={128}
              y={STAGE.y + 388}
              text="CONCEPT · NOT RELEASED"
              color={BLUE}
              size={12}
              tracking={5}
              opacity={ramp((t - 1.8) / 1.1) * 0.95}
            />
          </g>
        </g>

        {/* Fixed disclosure: this act must never read as shipped. */}
        <g opacity={ramp(t / 1.6)}>
          <path d="M 96 884 H 116" stroke={BLUE} strokeWidth="1" />
          <text
            x={128}
            y={890}
            fill={BLUE}
            fontFamily="MoDiBody, serif"
            fontSize="19"
            letterSpacing="1.6"
            opacity=".95"
          >
            未来方向 · 概念演示，尚未作为正式功能发布
          </text>
        </g>
      </Stage>
    </Act>
  );
};

export { TAU };
