import React from "react";
import { useCurrentFrame, useVideoConfig } from "remotion";
import {
  BLUE,
  Caption,
  Footer,
  InkStream,
  Scene,
  seed,
  serif,
  smooth,
  titleFont,
  WHITE,
} from "../visual";

export const Information: React.FC = () => {
  const frame = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = frame / fps;
  const travel = smooth((t - 1.2) / 3.7);
  const cloud = Math.sin(travel * Math.PI);
  const origin = [450, 610];
  const destination = [1440, 610];
  return (
    <Scene>
      <Caption eyebrow="NEXT / 未来方向 · 概念演示" title="灵感，无需重复。" />
      <svg
        width="1920"
        height="1080"
        viewBox="0 0 1920 1080"
        style={{ position: "absolute" }}
      >
        <InkStream
          time={t}
          from={[530, 610]}
          to={[1360, 610]}
          strength={0.22 + cloud * 0.55}
          spread={0.6}
        />
        {[origin, destination].map(([x, y], i) => (
          <g
            key={i}
            opacity={
              i === 0
                ? 1 - smooth((travel - 0.05) / 0.45)
                : smooth((travel - 0.55) / 0.45)
            }
            transform={`translate(${x} ${y})`}
          >
            <rect
              x="-220"
              y="-108"
              width="440"
              height="216"
              rx="18"
              fill="#0c151c"
              stroke="#607782"
              strokeWidth="1"
            />
            <path d="M -182 -66 H -148" stroke={BLUE} strokeWidth="3" />
            <text
              x="-182"
              y="-18"
              fill={WHITE}
              fontFamily={titleFont}
              fontSize="39"
            >
              让设备，自然相连。
            </text>
            <path
              d="M -182 23 H 167 M -182 48 H 114 M -182 73 H 144"
              stroke="#71808a"
              strokeWidth="2"
              opacity=".4"
            />
          </g>
        ))}
        {Array.from({ length: 260 }, (_, i) => {
          const u = seed(i + 31),
            v = seed(i + 61);
          const offset = cloud * 180;
          const x =
            origin[0] +
            (destination[0] - origin[0]) * travel +
            (u - 0.5) * 350 * (1 - cloud * 0.3);
          const y = 610 + (v - 0.5) * 160 + Math.sin(u * 14 + t * 2) * offset;
          return (
            <circle
              key={i}
              cx={x}
              cy={y}
              r={i % 12 === 0 ? 2.2 : 1}
              fill={i % 9 === 0 ? BLUE : WHITE}
              opacity={cloud * (0.2 + seed(i + 91) * 0.7)}
            />
          );
        })}
      </svg>
      <div
        style={{
          position: "absolute",
          left: 128,
          top: 850,
          fontFamily: serif,
          fontSize: 43,
          letterSpacing: 3,
          color: WHITE,
        }}
      >
        跨设备剪贴板
        <span style={{ color: BLUE, fontSize: 30, marginLeft: 24 }}>
          让连接，不止于声音
        </span>
      </div>
      <Footer text="未来方向 · 概念动画，尚未作为正式功能发布" accent />
    </Scene>
  );
};
