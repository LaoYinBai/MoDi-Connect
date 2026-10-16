import React from "react";
import {
  staticFile,
  useCurrentFrame,
  useVideoConfig,
} from "remotion";
import {
  BLUE,
  Caption,
  DataStream,
  Device,
  Floor,
  Footer,
  InkBrush,
  Scene,
  SceneDefs,
  smooth,
  UIDefs,
  UIPlate,
  Wave,
  WHITE,
} from "../visual";

/**
 * Act III — 声音自由流动 (13-23s)
 * The waveform leaves the phone as ink, crosses the dark, and rebuilds
 * itself on the computer. Halfway through we cut to the *real* Windows
 * surface so the promise is anchored to shipped software, not a mock-up.
 */
export const AudioJourney: React.FC = () => {
  const frame = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = frame / fps;

  // Phase A: the sound crosses the frame.
  const depart = smooth((t - 0.5) / 1.5);
  const arrive = smooth((t - 2.3) / 1.8);
  // Phase B: the real product surface takes over.
  const plate = smooth((t - 5.0) / 1.4);
  const shrink = 1 - plate * 0.34;

  return (
    <Scene>
      <Caption
        eyebrow="01 / SOUND IN MOTION"
        title="声音，自由流动。"
        at={-20}
        titleSize={94}
      />
      <svg
        width="1920"
        height="1080"
        viewBox="0 0 1920 1080"
        style={{ position: "absolute" }}
      >
        <UIDefs />
        <SceneDefs />
        <g
          opacity={1 - plate * 0.45}
          transform={`translate(${plate * -66} ${plate * -30}) scale(${shrink})`}
        >
          <Floor
            time={t}
            horizon={898}
            opacity={0.9}
            reflections={[
              { x: 430, y: 766, rx: 122, ry: 56 },
              { x: 1450, y: 768, rx: 248, ry: 60 },
            ]}
          />
          <InkBrush
            time={t}
            from={[500, 548]}
            to={[1290, 548]}
            width={26 + depart * 20}
            spread={0.75}
            strength={smooth(t / 1.4) * (1 - plate * 0.5)}
            bow={22}
            tail={0.42}
            seed={9}
          />
          <DataStream
            time={t}
            from={[470, 560]}
            to={[1400, 560]}
            progress={smooth((t - 0.3) / 2)}
            count={200}
            spread={1}
            seed={13}
          />
          {/* The travelling waveform: compressed at the sender, whole again
              at the receiver. */}
          <g opacity={1 - smooth((t - 4.4) / 1.6)}>
            <Wave
              x={690}
              y={560}
              width={620}
              time={t}
              amplitude={44 * (0.35 + arrive * 0.65)}
              opacity={smooth((t - 1.4) / 1.4) * (1 - arrive * 0.15)}
            />
            <Wave
              x={690}
              y={560}
              width={620}
              time={t + 0.5}
              amplitude={14 + 30 * depart}
              opacity={smooth((t - 2.6) / 1.6) * 0.4}
              mirrored
            />
          </g>
          <Device
            kind="phone"
            x={430}
            y={556}
            time={t}
            active={smooth(t / 1.2)}
            label="Android · 采集"
          />
          <Device
            kind="computer"
            x={1450}
            y={556}
            time={t + 0.2}
            active={smooth((t - 2.1) / 1.4)}
            label="Windows · 接收"
          />
          {/* Capture point on the phone emits the first packet. */}
          <circle
            cx="430"
            cy="511"
            r={3 + Math.sin(t * 4) * 1.2}
            fill={WHITE}
            opacity={smooth(t / 0.8)}
          />
          {/* Playback at the far end. */}
          {[0, 1, 2].map((i) => {
            const p = ((t * 0.5 + i / 3) % 1) * arrive;
            return (
              <circle
                key={i}
                cx={1450}
                cy={556}
                r={18 + p * 120}
                fill="none"
                stroke={BLUE}
                strokeWidth=".8"
                opacity={(1 - p) * 0.32 * arrive}
              />
            );
          })}
        </g>

        {/* Real product surface: the project's own Windows screenshot. */}
        <UIPlate
          id="win"
          src={staticFile("ui-windows.png")}
          x={1000}
          y={694}
          width={1180}
          height={664}
          time={t}
          opacity={plate}
          radius={8}
          caption="Windows 端真实界面 · 声音正在过桥"
        />
      </svg>
      <div
        style={{
          position: "absolute",
          left: 128,
          top: 502,
          fontSize: 44,
          letterSpacing: 4,
          color: "#d8e2e8",
          opacity: smooth(t - 1) * (1 - plate * 0.55),
        }}
      >
        手机里的声音，在电脑上继续。
      </div>
      <Footer text="采集手机端系统音频 / 麦克风 / 混音 · 虚拟麦克风输出需系统级虚拟声卡" />
    </Scene>
  );
};
