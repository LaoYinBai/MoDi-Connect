import { Composition, Folder } from "remotion";
import { AudioJourney } from "./scenes/AudioJourney";
import { Islands } from "./scenes/Islands";
import { Breakthrough } from "./scenes/Breakthrough";
import { Information } from "./scenes/Information";
import { Connections } from "./scenes/Connections";
import { Brand } from "./scenes/Brand";
import { Promo } from "./Promo";

export const RemotionRoot: React.FC = () => {
  return (
    <>
      <Composition
        id="MotionProof"
        component={AudioJourney}
        durationInFrames={300}
        fps={30}
        width={1920}
        height={1080}
      />
      <Composition
        id="MoDiPromo"
        component={Promo}
        durationInFrames={1350}
        fps={30}
        width={1920}
        height={1080}
      />
      <Folder name="Scenes">
        <Composition
          id="Islands"
          component={Islands}
          durationInFrames={180}
          fps={30}
          width={1920}
          height={1080}
        />
        <Composition
          id="Breakthrough"
          component={Breakthrough}
          durationInFrames={210}
          fps={30}
          width={1920}
          height={1080}
        />
        <Composition
          id="Information"
          component={Information}
          durationInFrames={240}
          fps={30}
          width={1920}
          height={1080}
        />
        <Composition
          id="Connections"
          component={Connections}
          durationInFrames={210}
          fps={30}
          width={1920}
          height={1080}
        />
        <Composition
          id="Brand"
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
