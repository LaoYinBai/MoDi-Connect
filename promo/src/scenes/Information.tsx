import React from "react";
import {
  staticFile,
  useCurrentFrame,
  useVideoConfig,
} from "remotion";
import {
  BLUE,
  Caption,
  Footer,
  InkBrush,
  Scene,
  seed,
  serif,
  smooth,
  UIDefs,
  UIPlate,
  WHITE,
  titleFont,
} from "../visual";

/**
 * Act IV — 信息无缝抵达 (23-31s)
 *
 * HONESTY BOUNDARY: cross-device clipboard is NOT a released capability.
 * The act therefore renders as a labelled concept: dashed frame, explicit
 * "未来方向 · 概念演示" eyebrow and a fixed footer. It must never read as
 * a delivered feature.
 */
export const Information: React.FC = () => {
  const frame = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = frame / fps;
  const travel = smooth((t - 1.4) / 3.4);
  const cloud = Math.sin(travel * Math.PI);
  const origin: [number, number] = [640, 630];
  const destination: [number, number] = [1430, 630];
  const cardW = 400;
  const cardH = 212;

  return (
    <Scene>
      <Caption
        eyebrow="NEXT / 未来方向 · 概念演示"
        title="灵感，无需重复。"
        titleSize={94}
      />
      <svg
        width="1920"
        height="1080"
        viewBox="0 0 1920 1080"
        style={{ position: "absolute" }}
      >
        <UIDefs />
        {/* Concept frame: an unmistakable "not shipped yet" signal. */}
        <rect
          x="46"
          y="42"
          width="1828"
          height="996"
          rx="18"
          fill="none"
          stroke={BLUE}
          strokeWidth="1.4"
          strokeDasharray="14 12"
          opacity={0.4}
        />

        <InkBrush
          time={t}
          from={[origin[0], origin[1]]}
          to={[destination[0], destination[1]]}
          width={20}
          spread={0.5}
          strength={0.22 + cloud * 0.6}
          bow={-30}
          tail={0.5}
          seed={17}
        />

        {/* The clipboard card, before and after the journey. */}
        {[origin, destination].map(([x, y], i) => (
          <g
            key={i}
            opacity={
              i === 0
                ? 1 - smooth((travel - 0.04) / 0.4)
                : smooth((travel - 0.62) / 0.4)
            }
            transform={`translate(${x} ${y})`}
          >
            <rect
              x={-cardW / 2}
              y={-cardH / 2}
              width={cardW}
              height={cardH}
              rx="16"
              fill="#0c151c"
              stroke="#5d7482"
              strokeWidth="1"
            />
            <path d={`M ${-cardW / 2 + 38} -66 H -114`} stroke={BLUE} strokeWidth="3" />
            <text
              x={-cardW / 2 + 38}
              y="-12"
              fill={WHITE}
              fontFamily={titleFont}
              fontSize="37"
            >
              让设备，自然相连。
            </text>
            <path
              d={`M ${-cardW / 2 + 38} 30 H ${cardW / 2 - 52} M ${-cardW / 2 + 38} 54 H ${
                cardW / 2 - 118
              } M ${-cardW / 2 + 38} 78 H ${cardW / 2 - 84}`}
              stroke="#6d7d88"
              strokeWidth="2"
              opacity=".42"
            />
          </g>
        ))}

        {/* Dissolution: the card becomes particles, crosses, re-forms. */}
        {Array.from({ length: 280 }, (_, i) => {
          const u = seed(i + 31);
          const v = seed(i + 61);
          const x =
            origin[0] +
            (destination[0] - origin[0]) * travel +
            (u - 0.5) * 380 * (1 - cloud * 0.35);
          const y =
            630 +
            (v - 0.5) * 190 +
            Math.sin(u * 14 + t * 2) * cloud * 150;
          return (
            <circle
              key={`d${i}`}
              cx={x}
              cy={y}
              r={i % 12 === 0 ? 2.2 : 1}
              fill={i % 9 === 0 ? BLUE : WHITE}
              opacity={cloud * (0.18 + seed(i + 91) * 0.68)}
            />
          );
        })}

        {/* The receiving side is a real Android surface, so the concept is
            demonstrated on the software that actually exists. */}
        <g
          opacity={smooth((t - 5.2) / 1.4) * 0.9}
          transform={`translate(${1492 + (1 - smooth((t - 5.2) / 1.4)) * 70} 660)`}
        >
          <UIPlate
            id="android"
            src={staticFile("ui-android.png")}
            x={0}
            y={0}
            width={188}
            height={418}
            time={t}
            radius={22}
            crop={{ x: 0, y: 930, w: 1080, h: 1480 }}
          />
        </g>
      </svg>

      <div
        style={{
          position: "absolute",
          left: 128,
          top: 828,
          fontFamily: serif,
          fontSize: 43,
          letterSpacing: 3,
          color: WHITE,
          opacity: smooth(t - 0.6),
        }}
      >
        跨设备剪贴板
        <span style={{ color: BLUE, fontSize: 29, marginLeft: 24 }}>
          概念设想 · 让连接不止于声音
        </span>
      </div>
      <Footer text="未来方向 · 概念动画，尚未作为正式功能发布" accent />
    </Scene>
  );
};
