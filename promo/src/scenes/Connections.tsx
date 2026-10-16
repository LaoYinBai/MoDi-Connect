import React from "react";
import { useCurrentFrame, useVideoConfig } from "remotion";
import {
  BLUE,
  Caption,
  Footer,
  Scene,
  smooth,
  WHITE,
  sans,
  titleFont,
} from "../visual";

export const Connections: React.FC = () => {
  const frame = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = frame / fps;
  const nodes = [
    { x: 380, y: 540, name: "LAN", note: "局域网 · 首选" },
    { x: 1470, y: 500, name: "Bluetooth", note: "近距离 · 次选" },
    { x: 430, y: 800, name: "Wi-Fi Direct", note: "直连 · 持续优化" },
    { x: 1470, y: 800, name: "USB", note: "有线 · 环境覆盖" },
  ];
  const active = Math.min(3, Math.max(0, Math.floor((t - 0.7) / 1.3)));
  return (
    <Scene>
      <Caption
        eyebrow="FOUR WAYS TO REACH EACH OTHER"
        title="因地制宜，自在连接。"
      />
      <svg
        width="1920"
        height="1080"
        viewBox="0 0 1920 1080"
        style={{ position: "absolute" }}
      >
        <g transform={`translate(960 650) rotate(${t * 3})`}>
          <ellipse
            rx="235"
            ry="165"
            fill="none"
            stroke="#34434e"
            strokeWidth=".8"
            transform="rotate(-22)"
          />
          <ellipse
            rx="190"
            ry="220"
            fill="none"
            stroke="#1f313f"
            strokeWidth=".8"
            transform="rotate(32)"
          />
          <circle r="88" fill="#09131c" stroke="#69828e" />
        </g>
        <text
          x="960"
          y="672"
          textAnchor="middle"
          fill={WHITE}
          fontFamily={titleFont}
          fontSize="64"
        >
          墨堤
        </text>
        {nodes.map((node, i) => {
          const opacity = smooth((t - i * 0.35) / 0.7);
          const selected = active === i;
          const startX = node.x < 960 ? node.x + 130 : node.x - 130;
          return (
            <g key={node.name} opacity={opacity}>
              <path
                d={`M ${startX} ${node.y} C ${startX + (node.x < 960 ? 190 : -190)} ${node.y}, ${960 + (node.x < 960 ? -160 : 160)} 650, ${960 + (node.x < 960 ? -90 : 90)} 650`}
                fill="none"
                stroke={selected ? BLUE : "#34444f"}
                strokeWidth={selected ? 1.6 : 0.7}
              />
              {selected && (
                <circle
                  cx={
                    startX +
                    (960 + (node.x < 960 ? -90 : 90) - startX) *
                      ((t * 0.75) % 1)
                  }
                  cy={node.y + (650 - node.y) * ((t * 0.75) % 1)}
                  r="3"
                  fill={BLUE}
                />
              )}
              <text
                x={node.x}
                y={node.y - 8}
                textAnchor="middle"
                fill={selected ? WHITE : "#a5b5bf"}
                fontFamily={sans}
                fontSize="40"
                letterSpacing="1"
              >
                {node.name}
              </text>
              <text
                x={node.x}
                y={node.y + 37}
                textAnchor="middle"
                fill={i === 2 ? "#9bb8c7" : "#728795"}
                fontFamily={sans}
                fontSize="26"
              >
                {node.note}
              </text>
            </g>
          );
        })}
      </svg>
      <Footer text="四种连接方式 · 当前单活跃链路 · 不自动无缝切换" />
    </Scene>
  );
};
