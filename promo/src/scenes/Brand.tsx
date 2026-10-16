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

export const Brand: React.FC = () => {
  const frame = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = frame / fps;
  const gather = smooth(t / 2.7);
  const end = 1 - smooth((t - 5.7) / 1.2);
  return (
    <div style={{ position: "absolute", inset: 0, color: WHITE, opacity: end }}>
      <svg
        width="1920"
        height="1080"
        viewBox="0 0 1920 1080"
        style={{ position: "absolute" }}
      >
        <InkBloom
          time={t}
          y={510}
          size={170 + smooth((t - 4.5) / 2) * 750}
          strength={smooth((t - 4.5) / 2) * 0.6}
        />
        {Array.from({ length: 44 }, (_, i) => {
          const radius = 90 + (1 - gather) * 500 + i * 1.7;
          const angle = (i / 44) * Math.PI * 2 + t * 0.06;
          const x = 960 + Math.cos(angle) * radius;
          const y = 390 + Math.sin(angle) * radius * 0.48;
          return (
            <path
              key={i}
              d={`M ${x} ${y} Q ${960 + (x - 960) * 0.5} ${390 + (y - 390) * 1.7} ${960 + Math.cos(angle + 0.9) * radius} ${390 + Math.sin(angle + 0.9) * radius * 0.48}`}
              stroke={i % 7 === 0 ? BLUE : WHITE}
              opacity={(1 - gather) * 0.12}
              strokeWidth="1"
              fill="none"
            />
          );
        })}
        {Array.from({ length: 360 }, (_, i) => {
          const angle = seed(i + 30) * Math.PI * 2;
          const radius = (80 + seed(i + 50) * 850) * (1 - gather) + 80;
          const tail = smooth((t - 4.6) / 2);
          return (
            <circle
              key={i}
              cx={960 + Math.cos(angle) * radius * (1 + tail * 3)}
              cy={315 + Math.sin(angle) * radius * 0.6 * (1 + tail * 3)}
              r={0.5 + seed(i + 95) * 1.4}
              fill={i % 12 === 0 ? BLUE : WHITE}
              opacity={(1 - gather) * 0.7 + tail * 0.14}
            />
          );
        })}
      </svg>
      <div
        style={{
          position: "absolute",
          top: 197,
          left: 0,
          width: 1920,
          display: "flex",
          flexDirection: "column",
          alignItems: "center",
          opacity: smooth((t - 0.7) / 1.2),
          transform: `translateY(${(1 - gather) * 20}px)`,
        }}
      >
        <Img
          src={staticFile("modi-icon.png")}
          style={{
            width: 154,
            height: 154,
            borderRadius: 38,
            filter: "grayscale(1)",
            marginBottom: 32,
          }}
        />
        <div
          style={{
            fontFamily: sans,
            fontWeight: 300,
            fontSize: 66,
            letterSpacing: 7,
          }}
        >
          MoDi Connect
        </div>
        <div
          style={{
            fontFamily: titleFont,
            fontSize: 126,
            letterSpacing: 18,
            marginTop: 8,
          }}
        >
          墨堤
        </div>
        <div
          style={{
            fontFamily: titleFont,
            fontSize: 64,
            letterSpacing: 6,
            marginTop: 28,
            opacity: smooth((t - 2) / 1),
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
            marginTop: 46,
            opacity: smooth((t - 2.8) / 1),
          }}
        >
          modiconnect.cn
        </div>
      </div>
    </div>
  );
};
