import React from "react";
import { useCurrentFrame, useVideoConfig } from "remotion";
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
  STAGE,
  Stage,
  STEEL,
  TickStream,
} from "../system";

/* ACT II — 破界 · 6–13s
 *
 * The dimension line from Act I becomes the subject. A filament of ink
 * travels down it, reaches the middle, and the line cracks: two halves
 * swing open, and the crack opens into a corridor of parallel rules with
 * data running through it. Nothing blooms outward — the connection is
 * *drawn*, ruled, and then it carries.
 */

const BASE = 728;
const PHONE = 620;
const DESK = 1500;
const GAP = 96;
const x1 = PHONE + GAP;
const x2 = DESK - GAP;
const LINE = BASE + 26;
const TAU = Math.PI * 2;

export const Breakthrough: React.FC = () => {
  const f = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = f / fps;

  const push = 1 + t * 0.006;
  const origin: [number, number] = [980, STAGE.y + STAGE.h * 0.52];

  const travelIn = damp(t / 1.5);
  const crack = ramp((t - 1.5) / 1.0);
  const open = damp((t - 2.6) / 2.2);
  const carry = ramp((t - 3.7) / 1.8);
  const live = damp((t - 3.2) / 1.6);

  const halfW = ((x2 - x1) / 2) * travelIn;
  const mid = (x1 + x2) / 2;
  const splay = open * 15;
  
  return (
    <Act>
      <Stage>
        <g
          transform={`translate(${origin[0] * (1 - push)} ${origin[1] * (1 - push)}) scale(${push})`}
        >
          <Chrome time={t} chapter="ACT II · 破界" intro={ramp(t / 1.5)} />

          <Ruler x={150} y={BASE} w={1620} ticks={54} major={6} opacity={0.6} />

          {/* The dimension guides carry over from Act I, so the cut lands on
              the same subject rather than on an empty plane. */}
          <g opacity={0.45 + travelIn * 0.55}>
            <path d={`M ${x1} 486 V ${LINE + 22}`} stroke={IRON} strokeWidth="0.7" />
            <path d={`M ${x2} 486 V ${LINE + 22}`} stroke={IRON} strokeWidth="0.7" />
          </g>

          {/* The corrupting line: ink runs down it, then it cracks.
              The halves splay vertically only — a lateral shift makes the
              two pieces read as separate rules rather than one broken one. */}
          <g>
            <path
              d={`M ${mid - halfW} ${LINE + splay * 0.5} H ${mid + halfW}`}
              stroke={STEEL}
              strokeWidth="0.9"
              opacity={0.8 - crack * 0.3}
            />
            <path
              d={`M ${mid - halfW} ${LINE + splay * 0.5} H ${
                mid - halfW + (x2 - x1) * travelIn * ramp(t / 1.4)
              }`}
              stroke={COLD}
              strokeWidth="1.4"
              opacity={0.9}
            />
            <path
              d={`M ${mid - halfW + 6} ${LINE - splay} L ${mid - 4} ${LINE - splay}`}
              fill="none"
              stroke={COLD}
              strokeWidth="1.6"
              opacity={open}
            />
            <path
              d={`M ${mid + 4} ${LINE + splay * 2} L ${mid + halfW - 6} ${
                LINE + splay * 2
              }`}
              fill="none"
              stroke={STEEL}
              strokeWidth="1.6"
              opacity={open}
            />
          </g>

          {/* Ignition: one cold point, then a hairline shock front. */}
          <circle
            cx={mid}
            cy={LINE}
            r={2.4 + crack * 2.6}
            fill={COLD}
            opacity={(1 - open * 0.7) * ramp(t / 0.9)}
          />
          {[0, 1].map((i) => {
            const p = ((t * 0.55 + i / 2) % 1) * live;
            return (
              <rect
                key={i}
                x={mid - p * 420}
                y={LINE - 0.7}
                width={p * 840}
                height={1.4}
                fill={BLUE}
                opacity={(1 - p) * 0.3 * live}
              />
            );
          })}
          {Array.from({ length: 26 }, (_, i) => {
            const a = (i / 26) * TAU;
            const r = crack * (30 + hash(i) * 60);
            return (
              <rect
                key={`s${i}`}
                x={mid + Math.cos(a) * r}
                y={LINE + Math.sin(a) * r * 0.7}
                width={1.4}
                height={1.4}
                fill={i % 6 === 0 ? BLUE : COLD}
                opacity={crack * (1 - crack) * 1.6}
              />
            );
          })}

          {/* The corridor: parallel rules carrying ticks across the gap. */}
          <g opacity={open}>
            <Lattice
              x={x1}
              y={LINE - 30}
              w={x2 - x1 - 40}
              h={62}
              time={t}
              lines={17}
              progress={open}
              opacity={carry}
              amplitude={0.2}
              accentEvery={6}
            />
            <TickStream
              x={x1}
              y={LINE - 30}
              w={x2 - x1 - 40}
              time={t}
              count={62}
              progress={open}
              spread={64}
              speed={0.28}
              opacity={carry}
            />
          </g>

          <Instrument
            kind="phone"
            cx={PHONE}
            cy={BASE - 168}
            time={t}
            live={live}
            tag="ANDROID"
          />
          <Instrument
            kind="desktop"
            cx={DESK}
            cy={BASE - 129}
            time={t}
            live={live}
            tag="WINDOWS"
          />

          <Micro
            x={mid}
            y={LINE - 78}
            text="LINK ESTABLISHED"
            anchor="middle"
            color={BLUE}
            size={11}
            tracking={5}
            opacity={carry}
          />
        </g>

        <g>
          <path
            d={`M 128 ${STAGE.y + 172} H ${128 + 40 * ramp(t / 1.2)}`}
            stroke={BLUE}
            strokeWidth="1.2"
          />
          <Micro
            x={128}
            y={STAGE.y + 206}
            text="6 — 13 SEC"
            color={ASH}
            size={12}
            tracking={4}
            opacity={ramp(t / 1.2)}
          />
          <g opacity={ramp((t - 0.6) / 1.1)}>
            <text
              x={128}
              y={STAGE.y + 340}
              fill={COLD}
              fontFamily="InkTitle, MoDiBody, serif"
              fontSize="88"
              letterSpacing="1"
            >
              打破边界。
            </text>
            <text
              x={128}
              y={STAGE.y + 430}
              fill={STEEL}
              fontFamily="InkTitle, MoDiBody, serif"
              fontSize="48"
              letterSpacing="1"
              opacity={ramp((t - 1.6) / 1.1)}
            >
              让连接自由发生。
            </text>
          </g>
        </g>
      </Stage>
    </Act>
  );
};
