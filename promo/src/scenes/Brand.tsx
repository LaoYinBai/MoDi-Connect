import React from "react";
import { Img, staticFile, useCurrentFrame, useVideoConfig } from "remotion";
import {
  BLUE,
  InkBloom,
  seed,
  smooth,
  titleFont,
  sans,
  WHITE,
} from "../visual";

/**
 * Act VI — 品牌收束 (38-45s)
 * Every particle in the film arrives at one point; the brand resolves out of
 * it, holds long enough to read, then a soft ink wash takes the frame to black.
 */
export const Brand: React.FC = () => {
  const frame = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = frame / fps;

  const gather = smooth(t / 1.5);
  const wash = smooth((t - 4.9) / 1.9);
  const end = 1 - smooth((t - 6.42) / 0.55);
  const textFade = 1 - smooth((t - 6.3) / 0.7);

  return (
    <div style={{ position: "absolute", inset: 0, color: WHITE, opacity: end }}>
      <svg
        width="1920"
        height="1080"
        viewBox="0 0 1920 1080"
        style={{ position: "absolute" }}
      >
        {/* Convergence of every stream in the film. */}
        {Array.from({ length: 300 }, (_, i) => {
          const angle = seed(i + 30) * Math.PI * 2;
          const startR = 320 + seed(i + 50) * 980;
          const r = startR * (1 - gather) + 26;
          const p = 1 - r / startR;
          const cx = 960 + Math.cos(angle) * r * 1.55;
          const cy = 470 + Math.sin(angle) * r * 0.86;
          return (
            <g key={i}>
              {p > 0.02 && (
                <line
                  x1={cx - Math.cos(angle) * 2 * (1 - gather) * 34}
                  y1={cy - Math.sin(angle) * 2 * (1 - gather) * 22}
                  x2={cx}
                  y2={cy}
                  stroke={i % 12 === 0 ? BLUE : WHITE}
                  strokeWidth={0.7 + seed(i + 95) * 1.1}
                  opacity={(1 - gather) * 0.55}
                  strokeLinecap="round"
                />
              )}
              <circle
                cx={cx}
                cy={cy}
                r={0.5 + seed(i + 95) * 1.3}
                fill={i % 12 === 0 ? BLUE : WHITE}
                opacity={(1 - gather) * 0.5 + Math.max(0, 1 - r / 200) * 0.25}
              />
            </g>
          );
        })}

        {/* Ignition bloom at the meeting point. */}
        <InkBloom
          time={t}
          x={960}
          y={470}
          size={40 + smooth(t / 1.5) * 150}
          squash={0.6}
          strength={smooth(t / 1.2) * 0.5 * (1 - wash * 0.4)}
          grow={smooth(t / 2)}
          seed={31}
          layers={7}
        />

        {/* Closing wash: the whole frame becomes ink, then black. */}
        <InkBloom
          time={t * 0.6 + 2}
          x={960}
          y={520}
          size={180 + wash * 1180}
          squash={0.62}
          strength={wash * 0.9}
          grow={wash}
          seed={37}
          layers={9}
        />
        <InkBloom
          time={t * 0.5 + 5}
          x={760 + wash * 500}
          y={470 + wash * 180}
          size={100 + wash * 780}
          squash={0.5}
          strength={wash * 0.6}
          grow={wash}
          seed={43}
          layers={7}
          accent={0.3}
        />
        <rect
          x="0"
          y="0"
          width="1920"
          height="1080"
          fill="#03060a"
          opacity={wash * 0.55}
        />
      </svg>

      <div
        style={{
          position: "absolute",
          top: 240,
          left: 0,
          width: 1920,
          display: "flex",
          flexDirection: "column",
          alignItems: "center",
          opacity: smooth((t - 0.9) / 1.2) * textFade,
          transform: `translateY(${(1 - smooth((t - 0.9) / 1.2)) * 22}px) scale(${
            1 + wash * 0.1
          })`,
        }}
      >
        <Img
          src={staticFile("modi-icon.png")}
          style={{
            width: 138,
            height: 138,
            borderRadius: 34,
            marginBottom: 30,
            filter: "grayscale(1) contrast(1.05) brightness(1.02)",
          }}
        />
        <div
          style={{
            fontFamily: sans,
            fontWeight: 300,
            fontSize: 64,
            letterSpacing: 7,
          }}
        >
          MoDi Connect
        </div>
        <div
          style={{
            fontFamily: titleFont,
            fontSize: 122,
            letterSpacing: 18,
            marginTop: 6,
            textShadow: "0 0 60px rgba(143,210,239,0.14)",
          }}
        >
          墨堤
        </div>
        <div
          style={{
            fontFamily: titleFont,
            fontSize: 62,
            letterSpacing: 6,
            marginTop: 26,
            opacity: smooth((t - 2.4) / 1),
          }}
        >
          连接，不应有界。
        </div>
        <div
          style={{
            fontFamily: sans,
            fontSize: 31,
            letterSpacing: 6,
            color: "#a5b8c5",
            marginTop: 40,
            opacity: smooth((t - 3.1) / 1),
          }}
        >
          modiconnect.cn
        </div>
        <div
          style={{
            fontFamily: sans,
            fontSize: 22,
            letterSpacing: 5,
            color: BLUE,
            marginTop: 18,
            opacity: smooth((t - 3.5) / 1) * 0.85,
          }}
        >
          MoDi Connect · 墨堤 v1.0.8 · Windows / Android
        </div>
      </div>
    </div>
  );
};
