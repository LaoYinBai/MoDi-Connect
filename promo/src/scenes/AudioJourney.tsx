import React from "react";
import { useCurrentFrame, useVideoConfig } from "remotion";
import {
  Atmosphere,
  Caption,
  Device,
  Footer,
  InkStream,
  Scene,
  smooth,
  Wave,
} from "../visual";

export const AudioJourney: React.FC = () => {
  const frame = useCurrentFrame();
  const { fps } = useVideoConfig();
  const t = frame / fps;
  return (
    <Scene>
      <Atmosphere time={t} />
      <Caption eyebrow="01 / SOUND IN MOTION" title="声音，自由流动。" />
      <svg
        width="1920"
        height="1080"
        viewBox="0 0 1920 1080"
        style={{ position: "absolute" }}
      >
        <Device
          kind="phone"
          x={400}
          y={590}
          time={t}
          active={smooth(t)}
          label="Android · 采集"
        />
        <InkStream
          time={t}
          from={[510, 590]}
          to={[1260, 590]}
          strength={smooth((t - 0.4) / 1.2)}
        />
        <Device
          kind="computer"
          x={1480}
          y={590}
          time={t + 0.2}
          active={smooth(t - 1.1)}
          label="Windows · 接收"
        />
        <Wave
          x={600}
          y={590}
          width={570}
          time={t}
          amplitude={41}
          opacity={smooth(t - 1.8) * 0.7}
        />
      </svg>
      <div
        style={{
          position: "absolute",
          left: 128,
          top: 850,
          fontSize: 46,
          letterSpacing: 4,
          color: "#d8e2e8",
          opacity: smooth(t - 1),
        }}
      >
        手机里的声音，在电脑上继续。
      </div>
      <Footer text="系统音频 / 麦克风 / 混音 · 依系统权限与输出配置使用" />
    </Scene>
  );
};
