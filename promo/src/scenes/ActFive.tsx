import React from "react";
import { useCurrentFrame, useVideoConfig } from "remotion";
import {
  Act,
  ASH,
  BLUE,
  Chrome,
  COLD,
  damp,
  IRON,
  Knot,
  Lattice,
  Micro,
  ramp,
  Ruler,
  STAGE,
  Stage,
  STEEL,
  TickStream,
} from "../system";

/* ACT V — 多种连接方式 · 31–38s
 *
 * HONESTY BOUNDARY. The four transports are alternatives on ONE active
 * session: they are never carrying traffic at the same time, and the app
 * does not silently auto-switch mid-stream — it drops the old link first
 * and reconnects. So only one path is energised at a time, every path is
 * drawn in its own medium (solid / long-dash / dot / double), and each
 * carries its real maturity wording instead of a uniform checkmark.
 */

type Rank = "recommended" | "available" | "evolving" | "setup";

type Link = {
  key: string;
  name: string;
  medium: string;
  rank: Rank;
  tag: string;
  from: [number, number];
  anchor: [number, number];
  dash?: string;
  double?: boolean;
  side: -1 | 1;
};

const RANK_COLOR: Record<Rank, string> = {
  recommended: BLUE,
  available: ASH,
  evolving: "#c9a86a",
  setup: IRON,
};

const HUB: [number, number] = [430, 632];

const LINKS: Link[] = [
  {
    key: "lan",
    name: "LAN",
    medium: "局域网 · mDNS",
    rank: "recommended",
    tag: "推荐",
    from: [150, 468],
    anchor: [HUB[0] - 62, HUB[1] - 30],
    side: -1,
  },
  {
    key: "wfd",
    name: "Wi-Fi Direct",
    medium: "扫码配对 · 容灾",
    rank: "evolving",
    tag: "持续优化",
    from: [150, 796],
    anchor: [HUB[0] - 62, HUB[1] + 30],
    dash: "20 8",
    side: -1,
  },
  {
    key: "bt",
    name: "Bluetooth",
    medium: "近距离",
    rank: "available",
    tag: "可用",
    from: [710, 468],
    anchor: [HUB[0] + 62, HUB[1] - 30],
    dash: "1.5 10",
    side: 1,
  },
  {
    key: "usb",
    name: "USB",
    medium: "有线兜底",
    rank: "setup",
    tag: "需系统设置",
    from: [710, 796],
    anchor: [HUB[0] + 62, HUB[1] + 30],
    double: true,
    side: 1,
  },
];

export const Connections: React.FC = () => {
  const f = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = f / fps;

  const converge = ramp((t - 4.6) / 2.2);

  return (
    <Act>
      <Stage>
        <Chrome time={t} chapter="ACT V · 连接方式" intro={ramp(t / 1.5)} />
        <Ruler x={150} y={880} w={1620} ticks={54} major={6} opacity={0.34} />

        {/* The node: ink filaments, drawn not glowing. Present from the first
            frame so the act does not open on an empty stage. */}
        <Knot
          cx={HUB[0]}
          cy={HUB[1]}
          scale={74}
          time={t}
          count={30}
          lead={0.36 + damp(t / 1.8) * 0.64}
          opacity={0.95}
          spread={1}
        />
        <circle
          cx={HUB[0]}
          cy={HUB[1]}
          r={44}
          fill="none"
          stroke={IRON}
          strokeWidth="0.8"
          opacity={0.7}
        />
        <Micro
          x={HUB[0]}
          y={HUB[1] + 5}
          text="墨堤"
          anchor="middle"
          color={COLD}
          size={22}
          tracking={3}
        />

        {LINKS.map((l, i) => {
          const appear = ramp((t - 0.5 - i * 0.42) / 0.8);
          // Only one transport is ever energised, and it takes its turn.
          const solo = Math.max(0, 1 - Math.abs(t - (1.3 + i * 0.95)) / 0.95);
          const live = solo * appear;
          const d = `M ${l.from[0]} ${l.from[1]} C ${l.from[0] + l.side * 120} ${
            l.from[1]
          }, ${HUB[0] - l.side * 120} ${HUB[1]}, ${l.anchor[0]} ${l.anchor[1]}`;
          return (
            <g key={l.key} opacity={appear}>
              <path
                d={d}
                fill="none"
                stroke={live > 0.25 ? BLUE : IRON}
                strokeWidth={live > 0.25 ? 1.5 : 0.9}
                strokeDasharray={l.dash}
                strokeLinecap="round"
              />
              {l.double && (
                <path
                  d={d}
                  fill="none"
                  stroke={live > 0.25 ? BLUE : "#25303a"}
                  strokeWidth="0.8"
                  transform="translate(0 5)"
                />
              )}
              {/* Traffic exists on the highlighted transport only. */}
              {Array.from({ length: 7 }, (_, k) => {
                const p = ((t * 0.5 + k / 7) % 1) * appear;
                const cx = l.from[0] + (l.anchor[0] - l.from[0]) * p;
                const cy = l.from[1] + (l.anchor[1] - l.from[1]) * p;
                return (
                  <rect
                    key={k}
                    x={cx}
                    y={cy}
                    width={2 + live * 4}
                    height={1.5}
                    fill={live > 0.2 ? BLUE : COLD}
                    opacity={0.16 + live * 0.72}
                  />
                );
              })}

              {/* Label block, kept inside the stage. */}
              <g opacity={appear}>
                <path
                  d={`M ${l.from[0]} ${l.from[1] + (l.from[1] < HUB[1] ? -16 : 16)} H ${
                    l.from[0] + 54
                  }`}
                  stroke={live > 0.25 ? BLUE : IRON}
                  strokeWidth="1"
                />
                <text
                  x={l.from[0]}
                  y={l.from[1] - 30}
                  fill={live > 0.25 ? COLD : STEEL}
                  fontFamily='ui-monospace, "Cascadia Mono", Consolas, monospace'
                  fontSize="27"
                  letterSpacing="1"
                >
                  {l.name}
                </text>
                <Micro
                  x={l.from[0]}
                  y={l.from[1] - 2}
                  text={l.medium}
                  color={ASH}
                  size={12}
                  tracking={2}
                />
                {/* Maturity chip: outline only, never a checkmark. */}
                <rect
                  x={l.from[0]}
                  y={l.from[1] + 10}
                  width={62 + l.tag.length * 17}
                  height={28}
                  rx={14}
                  fill="none"
                  stroke={RANK_COLOR[l.rank]}
                  strokeWidth="0.9"
                  opacity=".85"
                />
                <text
                  x={l.from[0] + 16}
                  y={l.from[1] + 30}
                  fill={RANK_COLOR[l.rank]}
                  fontFamily="MoDiBody, serif"
                  fontSize="17"
                  letterSpacing="1.4"
                >
                  {l.tag}
                </text>
              </g>
            </g>
          );
        })}

        {/* Convergence: whichever transport is used, one payload leaves. */}
        <Lattice
          x={HUB[0] + 90}
          y={HUB[1]}
          w={720}
          h={44}
          time={t}
          lines={13}
          progress={converge}
          opacity={0.95}
          amplitude={0.2}
          accentEvery={5}
        />
        <TickStream
          x={HUB[0] + 90}
          y={HUB[1]}
          w={720}
          time={t}
          count={54}
          progress={converge}
          spread={48}
          speed={0.26}
        />
        <Micro
          x={HUB[0] + 810}
          y={HUB[1] - 42}
          text="ONE PAYLOAD"
          anchor="end"
          color={BLUE}
          size={12}
          tracking={5}
          opacity={converge}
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
            text="31 — 38 SEC"
            color={ASH}
            size={12}
            tracking={4}
            opacity={ramp(t / 1.2)}
          />
          <g opacity={ramp((t - 0.4) / 1.1)}>
            <text
              x={128}
              y={STAGE.y + 252}
              fill={COLD}
              fontFamily="InkTitle, MoDiBody, serif"
              fontSize="76"
              letterSpacing="1"
            >
              因地制宜，自在连接。
            </text>
            <text
              x={1334}
              y={STAGE.y + 252}
              fill={STEEL}
              fontFamily="MoDiBody, serif"
              fontSize="30"
              letterSpacing="1.4"
              opacity={ramp((t - 0.9) / 1.1)}
            >
              不同链路，同一种连接体验。
            </text>
          </g>
        </g>

        {/* Fixed disclosure: the state of the transport layer. */}
        <g opacity={ramp(t / 1.6)}>
          <path d="M 96 884 H 116" stroke={IRON} strokeWidth="1" />
          <text
            x={128}
            y={890}
            fill={ASH}
            fontFamily="MoDiBody, serif"
            fontSize="19"
            letterSpacing="1.6"
            opacity=".88"
          >
            四种方式为可选替代 · 当前单活跃链路 · 切换时先断开旧链路再连接，非无缝自动切换
          </text>
        </g>
      </Stage>
    </Act>
  );
};
