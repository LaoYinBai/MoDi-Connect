import React from "react";
import { staticFile, useCurrentFrame, useVideoConfig } from "remotion";
import {
  Act,
  BLUE,
  Chrome,
  COLD,
  damp,
  Filament,
  hash,
  IRON,
  Micro,
  Plate,
  ramp,
  STAGE,
  Stage,
  STEEL,
} from "../system";

/* ACT VI — 品牌收束 · 38–45s
 *
 * Every filament drawn in the film converges onto one point and becomes the
 * brand knot. The mark resolves out of the ink and holds long enough to be
 * read. Then a cold-white rule opens from the centre of the stage and wipes
 * the frame to black — a clean instrument close, not a dissolve.
 */

const C: [number, number] = [960, 610];
const TAU = Math.PI * 2;

export const Brand: React.FC = () => {
  const f = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = f / fps;

  const gather = damp(t / 1.5);
  // Held long enough that the wordmark, tagline, address and version line can
  // all be read before the sweep takes them.
  const wipe = ramp((t - 4.9) / 1.55);
  const knotScale = 22 + damp((t - 0.5) / 1.6) * 132;

  return (
    <Act>
      <Stage>
        <Chrome time={t} chapter="ACT VI · 墨堤" intro={ramp(t / 1.5)} />

        {/* Converging filaments: the film's own line system closing in. */}
        <g opacity={1 - wipe}>
          {Array.from({ length: 34 }, (_, i) => {
            const a = (i / 34) * TAU + hash(i) * 0.4;
            const r0 = 200 + hash(i + 20) * 420;
            const r = r0 * (1 - gather) + 16;
            const cx = C[0] + Math.cos(a) * r * 1.5;
            const cy = C[1] + Math.sin(a) * r * 0.72;
            const tail = 0.05 + (1 - gather) * 0.34;
            return (
              <path
                key={i}
                d={`M ${cx} ${cy} L ${cx - Math.cos(a) * r0 * tail * 1.5} ${
                  cy - Math.sin(a) * r0 * tail * 0.72
                }`}
                stroke={i % 9 === 0 ? BLUE : COLD}
                strokeWidth={i % 9 === 0 ? 1 : 0.7}
                opacity={(1 - gather) * (0.16 + hash(i + 40) * 0.38)}
              />
            );
          })}
        </g>

        {/* Stage frame: always on, the way every other act opens on a ruled
            plane rather than on empty black. */}
        <Plate
          x={96}
          y={STAGE.y + 44}
          w={1728}
          h={STAGE.h - 88}
          bracket={30}
          color={IRON}
          opacity={0.5}
        />

        {/* The ink knot: partially drawn from the first frame, so the cut
            into the brand has ink on screen the instant it lands. */}
        <g opacity={1 - wipe}>
          {Array.from({ length: 30 }, (_, i) => (
            <Filament
              key={i}
              seed={i * 1.771 + 0.37}
              cx={C[0]}
              cy={C[1]}
              scale={knotScale}
              time={t}
              lead={0.55 + damp((t - 0.35 - i * 0.02) / 1.4) * 0.45}
              opacity={0.2 + (1 - Math.abs(i / 30 - 0.5) * 1.5) * 0.5}
              accent={i % 9 === 0}
            />
          ))}
        </g>

        {/* Brand block. */}
        <g opacity={(1 - wipe) * ramp((t - 0.85) / 1.2)}>
          <image
            href={staticFile("modi-icon.png")}
            x={C[0] - 62}
            y={C[1] - 182}
            width="124"
            height="124"
            style={{
              filter: "grayscale(1) contrast(1.06) brightness(1.04)",
            }}
          />
          <text
            x={C[0]}
            y={C[1] + 6}
            textAnchor="middle"
            fill={COLD}
            fontFamily='ui-monospace, "Cascadia Mono", Consolas, monospace'
            fontSize="46"
            letterSpacing="9"
            opacity={ramp((t - 1.1) / 1.1)}
          >
            MoDi Connect
          </text>
          <text
            x={C[0]}
            y={C[1] + 118}
            textAnchor="middle"
            fill={COLD}
            fontFamily="InkTitle, MoDiBody, serif"
            fontSize="112"
            letterSpacing="16"
            opacity={ramp((t - 1.5) / 1.1)}
          >
            墨堤
          </text>

          <path
            d={`M ${C[0] - 320 * ramp((t - 2.0) / 1.2)} ${C[1] + 164} H ${
              C[0] + 320 * ramp((t - 2.0) / 1.2)
            }`}
            stroke={IRON}
            strokeWidth="0.8"
            opacity=".8"
          />

          <text
            x={C[0]}
            y={C[1] + 220}
            textAnchor="middle"
            fill={STEEL}
            fontFamily="InkTitle, MoDiBody, serif"
            fontSize="54"
            letterSpacing="4"
            opacity={ramp((t - 2.2) / 1.1)}
          >
            连接，不应有界。
          </text>
          <text
            x={C[0]}
            y={C[1] + 276}
            textAnchor="middle"
            fill={BLUE}
            fontFamily='ui-monospace, "Cascadia Mono", Consolas, monospace'
            fontSize="24"
            letterSpacing="5"
            opacity={ramp((t - 2.9) / 1.1) * 0.92}
          >
            modiconnect.cn
          </text>
          <Micro
            x={C[0]}
            y={C[1] + 314}
            text="MoDi Connect · 墨堤 v1.0.8 · WINDOWS / ANDROID"
            anchor="middle"
            color={IRON}
            size={13}
            tracking={4}
            opacity={ramp((t - 3.3) / 1.1)}
          />
        </g>

        {/* The close: a single cold bar sweeps up through the stage and
            clears everything behind it to black. A scan, not a dissolve. */}
        <g opacity={wipe}>
          <rect
            x={0}
            y={STAGE.y + STAGE.h * (1 - wipe)}
            width={1920}
            height={STAGE.h * wipe}
            fill="#000000"
          />
          <rect
            x={0}
            y={STAGE.y + STAGE.h * (1 - wipe) - 1.6}
            width={1920}
            height={2}
            fill={COLD}
            opacity={0.9}
          />
          <rect
            x={0}
            y={STAGE.y + STAGE.h * (1 - wipe) - 6}
            width={1920}
            height={1}
            fill={BLUE}
            opacity={0.7}
          />
        </g>

        {/* Hard cut to full black, then hold. */}
        <rect
          x={0}
          y={0}
          width={1920}
          height={1080}
          fill="#000000"
          opacity={ramp((t - 5.74) / 0.5)}
        />
      </Stage>
    </Act>
  );
};
