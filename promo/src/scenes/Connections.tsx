import React from "react";
import { useCurrentFrame, useVideoConfig } from "remotion";
import {
  BLUE,
  BLUE_DIM,
  Caption,
  DataStream,
  Footer,
  InkBloom,
  Scene,
  sans,
  seed,
  smooth,
  WHITE,
  titleFont,
} from "../visual";

type Link = {
  name: string;
  note: string;
  /** Maturity tag shown with the link; drives its colour so no link reads
   *  as equally proven when it is not. */
  tag: "推荐" | "可用" | "持续优化" | "需系统设置";
  x: number;
  y: number;
  side: -1 | 1;
  /** Stroke signature so the four transports read as different media. */
  dash?: string;
  double?: boolean;
};

/**
 * Act V — 多种连接方式 (31-38s)
 *
 * HONESTY BOUNDARY: the four links are alternatives on one active session —
 * they are never simultaneously carrying traffic, and the app does not
 * silently auto-switch mid-stream (it disconnects the old link first and
 * then reconnects). Each link also carries its true maturity wording
 * (推荐 / 可用 / 持续优化 / 需系统设置) instead of a uniform checkmark.
 */
export const Connections: React.FC = () => {
  const frame = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = frame / fps;

  const hub: [number, number] = [860, 596];
  const links: Link[] = [
    { name: "LAN", note: "局域网 · mDNS", tag: "推荐", x: 372, y: 452, side: -1 },
    {
      name: "Wi-Fi Direct",
      note: "扫码配对 · 容灾",
      tag: "持续优化",
      x: 372,
      y: 792,
      side: -1,
      dash: "18 9",
    },
    { name: "Bluetooth", note: "近距离", tag: "可用", x: 1188, y: 452, side: 1, dash: "2 12" },
    {
      name: "USB",
      note: "有线兜底",
      tag: "需系统设置",
      x: 1188,
      y: 792,
      side: 1,
      double: true,
    },
  ];

  const converge = smooth((t - 4.4) / 2.2);

  return (
    <Scene>
      <Caption
        eyebrow="FOUR WAYS TO REACH EACH OTHER"
        title="因地制宜，自在连接。"
        titleSize={96}
      />
      <svg
        width="1920"
        height="1080"
        viewBox="0 0 1920 1080"
        style={{ position: "absolute" }}
      >
        {/* Hub: the ink core, still wet, slowly turning. */}
        <InkBloom
          time={t}
          x={hub[0]}
          y={hub[1]}
          size={210}
          squash={0.62}
          strength={smooth(t / 1.6) * 0.8}
          seed={21}
          layers={8}
        />
        <g transform={`translate(${hub[0]} ${hub[1]}) rotate(${t * 2.4})`}>
          <ellipse
            rx="218"
            ry="152"
            fill="none"
            stroke="#34434e"
            strokeWidth=".8"
            transform="rotate(-22)"
          />
          <ellipse
            rx="176"
            ry="204"
            fill="none"
            stroke="#22323e"
            strokeWidth=".8"
            transform="rotate(32)"
          />
          <circle r="84" fill="#08121a" stroke="#6b8492" />
        </g>
        <text
          x={hub[0]}
          y={hub[1] + 22}
          textAnchor="middle"
          fill={WHITE}
          fontFamily={titleFont}
          fontSize="62"
        >
          墨堤
        </text>

        {links.map((link, i) => {
          const appear = smooth((t - 0.5 - i * 0.42) / 0.8);
          const solo = Math.max(0, 1 - Math.abs(t - (1.1 + i * 0.95)) / 0.95);
          const startX = link.x + link.side * 128;
          const active = solo * appear;
          const d = `M ${startX} ${link.y} C ${startX + link.side * 180} ${link.y}, ${
            hub[0] - link.side * 150
          } ${hub[1]}, ${hub[0] - link.side * 84} ${hub[1]}`;
          return (
            <g key={link.name} opacity={appear}>
              <path
                d={d}
                fill="none"
                stroke={active > 0.25 ? BLUE : "#33434e"}
                strokeWidth={active > 0.25 ? 1.6 : 0.7}
                strokeDasharray={link.dash}
                strokeLinecap="round"
              />
              {link.double && (
                <path
                  d={d}
                  fill="none"
                  stroke={active > 0.25 ? BLUE_DIM : "#26343d"}
                  strokeWidth="0.7"
                  transform="translate(0 5)"
                />
              )}
              {/* Traffic only ever flows on the highlighted link. */}
              {Array.from({ length: 6 }, (_, k) => {
                const p = ((t * 0.55 + k / 6) % 1) * appear;
                const cx = startX + (hub[0] - link.side * 84 - startX) * p;
                const cy = link.y + (hub[1] - link.y) * p;
                return (
                  <circle
                    key={k}
                    cx={cx}
                    cy={cy}
                    r={1.4 + active * 1.8}
                    fill={active > 0.2 ? BLUE : WHITE}
                    opacity={0.2 + active * 0.7}
                  />
                );
              })}
              <text
                x={link.x}
                y={link.y - 12}
                textAnchor="middle"
                fill={active > 0.25 ? WHITE : "#9fb0bb"}
                fontFamily={sans}
                fontSize="39"
                letterSpacing="1"
              >
                {link.name}
              </text>
              <text
                x={link.x}
                y={link.y + 30}
                textAnchor="middle"
                fill={active > 0.25 ? "#a9c8d8" : "#6f8492"}
                fontFamily={sans}
                fontSize="25"
                letterSpacing="1"
              >
                {link.note}
              </text>
              {/* Maturity tag: an outline chip, deliberately quieter than the
                  link name so it informs without becoming a claim. */}
              <g opacity={appear * 0.95}>
                <rect
                  x={link.x - 62}
                  y={link.y + 48}
                  width="124"
                  height="36"
                  rx="18"
                  fill="none"
                  stroke={
                    link.tag === "持续优化"
                      ? "#c8a86a"
                      : link.tag === "推荐"
                        ? BLUE_DIM
                        : "#41525e"
                  }
                  strokeWidth="1"
                />
                <text
                  x={link.x}
                  y={link.y + 73}
                  textAnchor="middle"
                  fill={
                    link.tag === "持续优化"
                      ? "#d8bb84"
                      : link.tag === "推荐"
                        ? "#9fd0e4"
                        : "#8296a2"
                  }
                  fontFamily={sans}
                  fontSize="21"
                  letterSpacing="1"
                >
                  {link.tag}
                </text>
              </g>
            </g>
          );
        })}

        {/* Convergence: whatever the transport, the payload becomes one
            stream — the idea Act VI then gathers into the brand. */}
        <DataStream
          time={t}
          from={[hub[0] + 60, hub[1]]}
          to={[1876, hub[1]]}
          progress={converge}
          count={210}
          spread={0.85}
          seed={23}
        />
        <text
          x="1836"
          y={hub[1] + 44}
          textAnchor="end"
          fill="#7f939f"
          fontFamily={sans}
          fontSize="23"
          letterSpacing="2"
          opacity={converge * 0.9}
        >
          同一条数据流
        </text>

        {Array.from({ length: 20 }, (_, i) => {
          const p = (t * 0.3 + seed(i + 70)) % 1;
          return (
            <circle
              key={`f${i}`}
              cx={hub[0] + 120 + p * 300}
              cy={hub[1] + (seed(i + 33) - 0.5) * 220 * Math.sin(p * Math.PI)}
              r={0.7 + seed(i + 51) * 1.3}
              fill={i % 5 === 0 ? BLUE : WHITE}
              opacity={converge * 0.5 * (1 - p)}
            />
          );
        })}
      </svg>
      <Footer text="四种方式为可选替代 · 当前单活跃链路 · 切换时先断开旧链路再连接，非无缝自动切换" />
    </Scene>
  );
};
