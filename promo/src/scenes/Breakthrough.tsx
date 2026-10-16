import React from "react";
import { useCurrentFrame, useVideoConfig } from "remotion";
import {
  BLUE,
  Caption,
  Device,
  InkBloom,
  InkStream,
  Scene,
  seed,
  smooth,
  WHITE,
} from "../visual";

export const Breakthrough: React.FC = () => {
  const frame = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = frame / fps;
  const opened = smooth((t - 0.5) / 2.5);
  return (
    <Scene>
      <Caption
        eyebrow="FROM ISOLATION TO CONNECTION"
        title="打破边界。"
        subtitle="让连接，自由发生。"
      />
      <svg
        width="1920"
        height="1080"
        viewBox="0 0 1920 1080"
        style={{ position: "absolute" }}
      >
        <InkBloom time={t} size={160 + opened * 310} strength={opened * 0.75} />
        <Device kind="phone" x={400} y={650} time={t} active={opened * 0.75} />
        <Device
          kind="computer"
          x={1480}
          y={650}
          time={t}
          active={opened * 0.75}
        />
        <InkStream
          time={t + 0.6}
          from={[510, 650]}
          to={[510 + opened * 750, 650]}
          spread={1.7}
          strength={opened}
        />
        <circle
          cx="960"
          cy="650"
          r={8 + Math.sin(t * 2) * 2}
          fill={WHITE}
          opacity={1 - opened * 0.8}
        />
        {[1, 2, 3].map((i) => (
          <ellipse
            key={i}
            cx="960"
            cy="650"
            rx={40 + ((t * 0.25 + i * 0.25) % 1) * 330}
            ry={16 + ((t * 0.25 + i * 0.25) % 1) * 110}
            fill="none"
            stroke={BLUE}
            strokeWidth=".7"
            opacity={(1 - ((t * 0.25 + i * 0.25) % 1)) * 0.22 * opened}
          />
        ))}
        {Array.from({ length: 150 }, (_, i) => {
          const a = seed(i + 400) * Math.PI * 2;
          const d = (0.15 + seed(i + 430)) * opened * 300;
          return (
            <circle
              key={i}
              cx={960 + Math.cos(a + t * 0.05) * d}
              cy={650 + Math.sin(a + t * 0.05) * d * 0.5}
              r={0.4 + seed(i) * 1.1}
              fill={i % 6 === 0 ? BLUE : WHITE}
              opacity={opened * (1 - opened * 0.4) * 0.4}
            />
          );
        })}
      </svg>
    </Scene>
  );
};
