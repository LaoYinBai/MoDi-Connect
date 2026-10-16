import React from "react";
import { useCurrentFrame, useVideoConfig } from "remotion";
import {
  Caption,
  Device,
  Floor,
  Scene,
  SceneDefs,
  seed,
  smooth,
  WHITE,
  titleFont,
} from "../visual";

/**
 * Act I — 孤岛 (0-6s)
 * Two devices exist in the same dark room but nothing travels between them.
 * The camera pushes in slowly and never stops, so the stillness has tension.
 */
export const Islands: React.FC = () => {
  const frame = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = frame / fps;
  const push = 1 + t * 0.011;
  const reveal = smooth(t / 1.6);

  return (
    <Scene fadeIn={26}>
      <Caption eyebrow="MODI CONNECT / 墨堤" title="设备越来越多。" />
      <svg
        width="1920"
        height="1080"
        viewBox="0 0 1920 1080"
        style={{ position: "absolute" }}
      >
        <SceneDefs />
        <g
          transform={`translate(${960 * (1 - push)} ${560 * (1 - push)}) scale(${push})`}
          opacity={reveal}
        >
          <Floor
            time={t}
            horizon={900}
            reflections={[
              { x: 470, y: 792, rx: 128, ry: 62 },
              { x: 1442, y: 792, rx: 250, ry: 62 },
            ]}
          />
          {/* A cold seam of light stands between the two devices: the
              boundary the film is about to dissolve. */}
          <path
            d="M 958 300 V 862"
            stroke={WHITE}
            strokeWidth="1"
            opacity={0.14 + Math.sin(t * 0.9) * 0.05}
          />
          {Array.from({ length: 26 }, (_, i) => (
            <path
              key={i}
              d={`M ${944 + i * 1.4} 330 V 834`}
              stroke={WHITE}
              opacity={0.014 * (1 - Math.abs(i - 12.5) / 12.5)}
            />
          ))}
          {Array.from({ length: 34 }, (_, i) => {
            const y = 320 + seed(i + 90) * 520;
            const d = 6 + ((t * 26 + seed(i + 12) * 60) % 60);
            const left = i % 2 === 0;
            return (
              <line
                key={`d${i}`}
                x1={left ? 958 - d : 958 + d}
                x2={left ? 958 - 5 : 958 + 5}
                y1={y}
                y2={y}
                stroke={WHITE}
                strokeWidth=".8"
                opacity={0.18 * (1 - d / 70)}
              />
            );
          })}
          <Device kind="phone" x={470} y={556} time={t} label="Android" />
          <Device kind="computer" x={1442} y={556} time={t} label="Windows" />
        </g>
      </svg>
      <div
        style={{
          position: "absolute",
          left: 128,
          top: 858,
          fontFamily: titleFont,
          fontSize: 58,
          letterSpacing: 2,
          opacity: smooth((t - 2.5) / 0.8),
          transform: `translateY(${(1 - smooth((t - 2.5) / 0.8)) * 20}px)`,
        }}
      >
        连接，却不该越来越复杂。
      </div>
    </Scene>
  );
};
