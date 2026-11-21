using System.Buffers.Binary;
using System.Text;
using Xunit;
using Candidate = MoDi.Protocol;

namespace MoDi.Protocol.Adapter.Tests;

public sealed partial class CandidateRecordReaderTests
{
    private sealed partial class AdmissionPeer
    {
        private readonly byte _role;
        private byte[] Business => Enumerable.Repeat((byte)(_id + 10), 16).ToArray();
        private byte[] Budget => Enumerable.Repeat((byte)(_id + 20), 16).ToArray();
        internal uint ChannelAlias { get; private set; }
        internal bool ChannelClosing { get; private set; }
        internal bool ChannelClosed { get; private set; }
        internal ProtocolHostMessage.Delivery? Delivery { get; private set; }

        private ProtocolHostMessage? _messageOwner;

        internal Task OpenBusinessChannelAsync(ulong now) => RunChannelCommandAsync(12, writer =>
        {
            writer.Write(Business);
            WriteText(writer, "community.example");
            WriteText(writer, "1");
            WriteText(writer, "fixture");
            writer.Write((byte)3);
            writer.Write((byte)1);
            writer.Write(512u);
            writer.Write(0u);
            writer.Write(2048UL);
            writer.Write((byte)1);
            WriteText(writer, "community.test");
            writer.Write(Budget);
            writer.Write(1UL);
            writer.Write((ushort)0);
        }, now);

        internal Task SendBusinessMessageAsync(ReadOnlyMemory<byte> payload, ulong now) => RunChannelCommandAsync(4, writer =>
        {
            writer.Write(ChannelAlias);
            writer.Write(Business);
            writer.Write(0u);
            writer.Write((uint)payload.Length);
            writer.Write(payload.Span);
        }, now);

        internal Task CloseBusinessChannelAsync(ulong now) => RunChannelCommandAsync(6, writer =>
        {
            writer.Write(ChannelAlias);
            writer.Write(Business);
            writer.Write((byte)2);
            writer.Write((byte)0);
            writer.Write((ushort)0);
        }, now);

        internal async Task ReleaseDeliveredMessageAsync(ulong now)
        {
            var delivery = Assert.IsType<ProtocolHostMessage.Delivery>(Delivery);
            var result = await _native.DriveAsync(_messageOwner!.Release(delivery), now, 1);
            Assert.Equal(Candidate.NativeStatus.Ok, result.Status);
            Delivery = null;
        }

        private async Task RunChannelCommandAsync(ushort opcode, Action<BinaryWriter> encode, ulong now)
        {
            var result = await _native.DriveAsync(_io.Command(opcode, Encode(encode)), now, 1);
            Assert.Equal(Candidate.NativeStatus.Ok, result.Status);
        }

        private ProtocolHostReceipt? HandleChannelOutput(ushort opcode, byte[] output)
        {
            switch (opcode)
            {
                case 5:
                    ulong request = BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(32));
                    uint alias = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(40));
                    return new(_io.Command(5, Encode(writer =>
                    {
                        writer.Write(request);
                        writer.Write(alias);
                        writer.Write(output.AsSpan(58, 16));
                        writer.Write(Business);
                        writer.Write((byte)1);
                        writer.Write(Budget);
                        writer.Write(1UL);
                        writer.Write((byte)3);
                        writer.Write((byte)1);
                        WriteText(writer, "community.test");
                        writer.Write(1024UL);
                        writer.Write(2048UL);
                        writer.Write((ushort)0);
                    })));
                case 6:
                    Assert.Null(Delivery);
                    _messageOwner = new ProtocolHostMessage(_io, _instance, ChannelAlias, Business, (byte)(1 - _role), 512);
                    Delivery = _messageOwner.Read(output);
                    break;
                case 8:
                    uint changed = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(32));
                    if (output[36] == 3) ChannelAlias = changed;
                    if (changed == ChannelAlias)
                    {
                        if (output[36] == 5) ChannelClosing = true;
                        if (output[36] == 6) ChannelClosed = true;
                    }
                    break;
            }
            return null;
        }

        private static void WriteText(BinaryWriter writer, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            writer.Write(checked((ushort)bytes.Length));
            writer.Write(bytes);
        }
    }
}
