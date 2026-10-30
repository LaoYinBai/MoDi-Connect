namespace MoDi.Desktop;

// Native output replacement for historical algorithm comparison; never shipped.
public sealed class AudioRouter
{
    public List<float[]> Frames { get; } = [];
    public bool IsSpeakerReady => true;
    public void OnAudioFrame(float[] pcm) => Frames.Add(pcm.ToArray());
}
