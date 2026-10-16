import React from "react";
import { useCurrentFrame, useVideoConfig } from "remotion";
import { Caption, Device, Scene, smooth, WHITE, titleFont } from "../visual";

export const Islands: React.FC = () => {
  const frame = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = frame / fps;
  return (
    <Scene>
      <Caption eyebrow="MODI CONNECT / 墨堤" title="设备越来越多。" />
      <svg
        width="1920"
        height="1080"
        viewBox="0 0 1920 1080"
        style={{ position: "absolute" }}
      >
        <g
          transform={`translate(${960 * (1 - (1 + t * 0.008))} ${550 * (1 - (1 + t * 0.008))}) scale(${1 + t * 0.008})`}
          opacity={smooth(t / 1.4)}
        >
          <Device kind="phone" x={500} y={590} time={t} label="Android" />
          <Device kind="computer" x={1410} y={590} time={t} label="Windows" />
          <path d="M 960 370 V 800" stroke={WHITE} opacity=".17" />
          {Array.from({ length: 20 }, (_, i) => (
            <path
              key={i}
              d={`M ${947 + i * 1.4} 385 V 785`}
              stroke={WHITE}
              opacity={0.012 * (1 - Math.abs(i - 10) / 10)}
            />
          ))}
        </g>
      </svg>
      <div
        style={{
          position: "absolute",
          left: 128,
          top: 855,
          fontFamily: titleFont,
          fontSize: 58,
          letterSpacing: 2,
          opacity: smooth((t - 2.4) / 0.8),
          transform: `translateY(${(1 - smooth((t - 2.4) / 0.8)) * 20}px)`,
        }}
      >
        连接，却不该越来越复杂。
      </div>
    </Scene>
  );
};
