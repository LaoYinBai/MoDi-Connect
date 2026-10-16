import { Composition, Folder } from "remotion";
import { Islands } from "./scenes/ActOne";
import { Breakthrough } from "./scenes/ActTwo";
import { AudioJourney } from "./scenes/ActThree";
import { Information } from "./scenes/ActFour";
import { Connections } from "./scenes/ActFive";
import { Brand } from "./scenes/ActSix";
import { Promo } from "./Timeline";

export const RemotionRoot: React.FC = () => {
  return (
    <>
      <Composition
        id="MoDiPromo"
        component={Promo}
        durationInFrames={1350}
        fps={30}
        width={1920}
        height={1080}
      />
      {/* Isolated proof render: act III at full resolution. */}
      <Composition
        id="MotionProof"
        component={AudioJourney}
        durationInFrames={300}
        fps={30}
        width={1920}
        height={1080}
      />
      <Folder name="Acts">
        <Composition
          id="ActI-Islands"
          component={Islands}
          durationInFrames={180}
          fps={30}
          width={1920}
          height={1080}
        />
        <Composition
          id="ActII-Breakthrough"
          component={Breakthrough}
          durationInFrames={210}
          fps={30}
          width={1920}
          height={1080}
        />
        <Composition
          id="ActIII-Audio"
          component={AudioJourney}
          durationInFrames={300}
          fps={30}
          width={1920}
          height={1080}
        />
        <Composition
          id="ActIV-Information"
          component={Information}
          durationInFrames={240}
          fps={30}
          width={1920}
          height={1080}
        />
        <Composition
          id="ActV-Connections"
          component={Connections}
          durationInFrames={210}
          fps={30}
          width={1920}
          height={1080}
        />
        <Composition
          id="ActVI-Brand"
          component={Brand}
          durationInFrames={210}
          fps={30}
          width={1920}
          height={1080}
        />
      </Folder>
    </>
  );
};
