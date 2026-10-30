using MoDi.App.Contracts.Channels;

namespace MoDi.App.Contracts.Tests.Plugins;

public sealed class ChannelMessageContractTests
{
    [Fact]
    public void Sequence_width_and_value_follow_the_shared_cross_platform_vectors()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "version.json"))) root = root.Parent!;
        foreach (var line in File.ReadLines(Path.Combine(root.FullName, "scripts/architecture/nextcore2-channel-sequence-vectors.tsv")).Skip(1))
        {
            var columns = line.Split('\t'); var value = ulong.Parse(columns[0]); var bits = int.Parse(columns[1]);
            if (bool.Parse(columns[2])) { var sequence = ChannelSequence.From(value, bits); Assert.Equal(value, sequence.Value); Assert.Equal(bits, sequence.BitWidth); }
            else Assert.Throws<ArgumentOutOfRangeException>(() => ChannelSequence.From(value, bits));
        }
    }
    [Fact]
    public void Message_snapshots_payload_and_never_invents_a_missing_sequence()
    {
        byte[] payload = [1, 2, 3]; var message = new ChannelMessage(payload);
        payload[0] = 9; Assert.Equal(new byte[] { 1, 2, 3 }, message.Payload.ToArray()); Assert.Null(message.Sequence);
        Assert.Throws<ArgumentException>(() => new ChannelMessage(payload, default(ChannelSequence)));
        Assert.True(typeof(IChannelLease).IsAssignableFrom(typeof(IChannelMessageLease)));
    }
}
