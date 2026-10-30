namespace MoDi.AudioBaseline { public sealed class AudioConfig { public static AudioConfig Default { get; } = new(); } }
namespace MoDi.Core
{
    // Only the historical router's native port shape, never a production dependency.
    public interface IAudioRenderer
    {
        bool IsReady { get; }
        bool Prepare(MoDi.AudioBaseline.AudioConfig config);
        void Play(); void Stop(); void Release();
        void FeedPcm(byte[] data, int offset, int count);
    }
}
