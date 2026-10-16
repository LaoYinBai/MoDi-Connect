import React from "react";
import { useCurrentFrame, useVideoConfig } from "remotion";
import {
  BLUE,
  Caption,
  DataStream,
  Device,
  Floor,
  InkBloom,
  InkBrush,
  Scene,
  SceneDefs,
  seed,
  smooth,
  WHITE,
} from "../visual";

/**
 * Act II — 破界 (6-13s)
 * A single point of light becomes a wet ink channel, then a data stream.
 * The music steps up here; the visuals answer with an outward bloom.
 */
export const Breakthrough: React.FC = () => {
  const frame = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = frame / fps;
  const spark = smooth(t / 0.75);
  const open = smooth((t - 0.55) / 2.6);
  const channel = smooth((t - 1.9) / 2.5);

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
        <SceneDefs />
        <Floor
          time={t}
          horizon={898}
          opacity={0.9}
          reflections={[
            { x: 430, y: 810, rx: 122, ry: 58 },
            { x: 1450, y: 812, rx: 248, ry: 62 },
          ]}
        />
        {/* Ink seeps out of the ignition point and never fully stops moving. */}
        <InkBloom
          time={t}
          x={960}
          y={600}
          size={120 + open * 470}
          squash={0.66}
          strength={open * 0.95}
          grow={open}
          seed={3}
          layers={11}
        />
        <InkBloom
          time={t * 0.8 + 1.4}
          x={960}
          y={640}
          size={60 + open * 210}
          squash={0.5}
          strength={open * 0.55}
          grow={open}
          seed={11}
          layers={7}
          accent={0.3}
        />

        <Device kind="phone" x={430} y={600} time={t} active={open * 0.8} />
        <Device kind="computer" x={1450} y={600} time={t} active={open * 0.8} />
        {/* The bridge: a wet brush stroke that becomes a data channel. */}
        <InkBrush
          time={t}
          from={[470, 555]}
          to={[1410, 555]}
          width={34 + channel * 30}
          spread={0.9}
          strength={smooth((t - 0.9) / 1.6)}
          bow={-34}
          tail={0.5}
          seed={5}
        />
        <DataStream
          time={t}
          from={[470, 555]}
          to={[1410, 555]}
          progress={channel}
          count={210}
          spread={1.05}
          seed={7}
        />

        {/* Ignition */}
        <circle
          cx="960"
          cy="600"
          r={4 + spark * 10 + Math.sin(t * 3.1) * 1.6}
          fill={WHITE}
          opacity={(1 - open * 0.85) * spark}
        />
        <circle
          cx="960"
          cy="600"
          r={20 + spark * 90}
          fill="none"
          stroke={BLUE}
          strokeWidth="1.1"
          opacity={(1 - spark) * 0.5}
        />
        {[0, 1, 2].map((i) => {
          const p = (t * 0.3 + i / 3) % 1;
          return (
            <ellipse
              key={i}
              cx="960"
              cy="600"
              rx={40 + p * 430}
              ry={18 + p * 168}
              fill="none"
              stroke={BLUE}
              strokeWidth=".7"
              opacity={(1 - p) * 0.26 * open}
            />
          );
        })}
        {Array.from({ length: 130 }, (_, i) => {
          const a = seed(i + 400) * Math.PI * 2;
          const d = (0.12 + seed(i + 430)) * open * 420;
          return (
            <circle
              key={`p${i}`}
              cx={960 + Math.cos(a + t * 0.05) * d}
              cy={600 + Math.sin(a + t * 0.05) * d * 0.5}
              r={0.4 + seed(i) * 1.1}
              fill={i % 6 === 0 ? BLUE : WHITE}
              opacity={open * 0.42}
            />
          );
        })}
      </svg>
    </Scene>
  );
};
