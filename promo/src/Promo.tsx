import React from "react";
import {
  AbsoluteFill,
  interpolate,
  Sequence,
  useCurrentFrame,
  useVideoConfig,
} from "remotion";
import { Atmosphere, smooth } from "./visual";
import { Islands } from "./scenes/Islands";
import { Breakthrough } from "./scenes/Breakthrough";
import { AudioJourney } from "./scenes/AudioJourney";
import { Information } from "./scenes/Information";
import { Connections } from "./scenes/Connections";
import { Brand } from "./scenes/Brand";

export const Promo: React.FC = () => {
  const f = useCurrentFrame();
  const { fps } = useVideoConfig();
  return (
    <AbsoluteFill
      style={{
        background: "black",
        opacity: smooth(f / 20) * (1 - smooth((f - 1341) / 9)),
      }}
    >
      {/* The backdrop dissolves from frame 1128 so the closing ink wash can
          land on true black instead of a lifted grey. */}
      <Atmosphere
        time={f / fps}
        show={interpolate(f, [1128, 1218], [1, 0], {
          extrapolateLeft: "clamp",
          extrapolateRight: "clamp",
        })}
      />
      <Sequence
        name="孤岛"
        durationInFrames={6 * fps}
        premountFor={fps}
      >
        <Islands />
      </Sequence>
      <Sequence
        name="破界"
        from={6 * fps}
        durationInFrames={7 * fps}
        premountFor={fps}
      >
        <Breakthrough />
      </Sequence>
      <Sequence
        name="声音 · 当前能力"
        from={13 * fps}
        durationInFrames={10 * fps}
        premountFor={fps}
      >
        <AudioJourney />
      </Sequence>
      <Sequence
        name="剪贴板 · 未来概念"
        from={23 * fps}
        durationInFrames={8 * fps}
        premountFor={fps}
      >
        <Information />
      </Sequence>
      <Sequence
        name="连接方式"
        from={31 * fps}
        durationInFrames={7 * fps}
        premountFor={fps}
      >
        <Connections />
      </Sequence>
      <Sequence
        name="品牌收束"
        from={38 * fps}
        durationInFrames={7 * fps}
        premountFor={fps}
      >
        <Brand />
      </Sequence>
    </AbsoluteFill>
  );
};
