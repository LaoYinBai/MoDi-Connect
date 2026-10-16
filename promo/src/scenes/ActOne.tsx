import React from "react";
import { useCurrentFrame, useVideoConfig } from "remotion";
import {
  Act,
  BLUE,
  Chrome,
  COLD,
  damp,
  hash,
  Instrument,
  IRON,
  Micro,
  ramp,
  Ruler,
  STAGE,
  Stage,
  STEEL,
} from "../system";

/* ACT I — 孤岛 · 0–6s
 *
 * The copy is anchored top-left and the two instruments sit right of it on
 * one ruled plane. A cold dimension line runs between them: exactly one
 * measurement, drawn and redrawn against them, and still nothing crosses.
 * The camera holds a long, almost imperceptible push. The tension is that
 * the plane is fully occupied while the middle stays empty.
 */

const BASE = 728;
const PHONE = 620;
const DESK = 1500;
const TAU = Math.PI * 2;

export const Islands: React.FC = () => {
  const f = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = f / fps;

  const push = 1 + t * 0.0085;
  const origin: [number, number] = [980, STAGE.y + STAGE.h * 0.52];

  const ruleDraw = damp(t / 1.5);
  const gap = 96 + (1 - ruleDraw) * 160;
  const x1 = PHONE + gap;
  const x2 = DESK - gap;
  const measure = ramp((t - 1.7) / 1.1);
  const arrive = ramp((t - 0.5) / 1.3);

  return (
    <Act>
      <Stage>
        <g
          transform={`translate(${origin[0] * (1 - push)} ${origin[1] * (1 - push)}) scale(${push})`}
        >
          <Chrome time={t} chapter="ACT I · 孤岛" intro={ramp(t / 1.5)} />

          {/* The shared ruled plane. */}
          <Ruler x={200} y={BASE} w={1580} ticks={52} major={6} opacity={0.75} />

          {/* Dimension line: the one measurement in the frame. */}
          <g opacity={ruleDraw}>
            <path d={`M ${x1} 486 V ${BASE + 22}`} stroke={IRON} strokeWidth="0.7" />
            <path d={`M ${x2} 486 V ${BASE + 22}`} stroke={IRON} strokeWidth="0.7" />
            <path
              d={`M ${x1} ${BASE + 22} H ${x1 + (x2 - x1) * measure}`}
              stroke={STEEL}
              strokeWidth="0.9"
              opacity=".85"
            />
            <path
              d={`M ${x1} ${BASE + 16} V ${BASE + 28} M ${x2} ${BASE + 16} V ${BASE + 28}`}
              stroke={STEEL}
              strokeWidth="0.9"
              opacity=".6"
            />
            <Micro
              x={(x1 + x2) / 2}
              y={BASE + 58}
              text="NO LINK ESTABLISHED"
              anchor="middle"
              color={STEEL}
              size={11}
              tracking={5}
              opacity={measure * 0.8}
            />
          </g>

          <Instrument
            kind="phone"
            cx={PHONE}
            cy={BASE - 168}
            time={t}
            live={0}
            tag="ANDROID"
            dim={arrive}
          />
          <Instrument
            kind="desktop"
            cx={DESK}
            cy={BASE - 129}
            time={t}
            live={0}
            tag="WINDOWS"
            dim={arrive}
          />

          {/* Ten hairline ticks hanging in the gap, drifting apart: the
              number of things that need connecting keeps growing. */}
          {Array.from({ length: 10 }, (_, i) => {
            const u = (i + 0.5) / 10;
            const spread = 0.5 + (1 - ramp(t / 3.2)) * 0.34;
            const x = (x1 + x2) / 2 + (u - 0.5) * (x2 - x1) * spread;
            const drift = Math.sin(t * 0.42 + hash(i) * TAU) * 7;
            return (
              <rect
                key={i}
                x={x}
                y={BASE - 206 + hash(i + 5) * 116 + drift}
                width={1.2}
                height={12 + hash(i + 9) * 17}
                fill={COLD}
                opacity={(0.12 + hash(i + 17) * 0.2) * arrive}
              />
            );
          })}
        </g>

        {/* Copy block, anchored in the empty upper-left of the stage. */}
        <g>
          <path
            d={`M 128 258 H ${128 + 44 * ramp(t / 1.1)}`}
            stroke={BLUE}
            strokeWidth="1.2"
          />
          <g opacity={ramp((t - 0.5) / 1.1)}>
            <text
              x={128}
              y={368}
              fill={COLD}
              fontFamily="InkTitle, MoDiBody, serif"
              fontSize="88"
              letterSpacing="1"
            >
              设备越来越多。
            </text>
            <text
              x={128}
              y={470}
              fill={STEEL}
              fontFamily="InkTitle, MoDiBody, serif"
              fontSize="48"
              letterSpacing="1"
              opacity={ramp((t - 2.5) / 1.1)}
            >
              连接，却不该越来越复杂。
            </text>
          </g>
        </g>
      </Stage>
    </Act>
  );
};
