import React from "react";
import {
  AbsoluteFill,
  Sequence,
  useCurrentFrame,
  useVideoConfig,
} from "remotion";
import { ramp } from "./system";
import { Islands } from "./scenes/ActOne";
import { Breakthrough } from "./scenes/ActTwo";
import { AudioJourney } from "./scenes/ActThree";
import { Information } from "./scenes/ActFour";
import { Connections } from "./scenes/ActFive";
import { Brand } from "./scenes/ActSix";

/* The film: 45 s at 30 fps, six acts, cut on the second.
 *   0– 6  孤岛        two instruments, no link
 *   6–13  破界        the line cracks and carries
 *  13–23  声音自由流动  the waveform crosses, then the real surface
 *  23–31  信息无缝抵达  labelled concept — clipboard is not shipped
 *  31–38  多种连接方式  four transports, graded by real maturity
 *  38–45  品牌收束      the ink resolves, a rule closes the frame
 */
const CUTS = [0, 6, 13, 23, 31, 38, 45] as const;

export const Promo: React.FC = () => {
  const f = useCurrentFrame();
  const { fps, durationInFrames } = useVideoConfig();
  const acts = [
    <Islands key="one" />,
    <Breakthrough key="two" />,
    <AudioJourney key="three" />,
    <Information key="four" />,
    <Connections key="five" />,
    <Brand key="six" />,
  ];
  return (
    <AbsoluteFill
      style={{
        background: "#000000",
        // The film is black outside the stage; these only soften the very
        // first and last few frames so no player shows a flash.
        opacity: ramp(f / 16) * (1 - ramp((f - (durationInFrames - 8)) / 8)),
      }}
    >
      {acts.map((act, i) => (
        <Sequence
          key={i}
          name={`ACT ${"I".repeat(i + 1)}`}
          from={CUTS[i] * fps}
          durationInFrames={(CUTS[i + 1] - CUTS[i]) * fps}
          premountFor={fps}
        >
          {act}
        </Sequence>
      ))}
    </AbsoluteFill>
  );
};
