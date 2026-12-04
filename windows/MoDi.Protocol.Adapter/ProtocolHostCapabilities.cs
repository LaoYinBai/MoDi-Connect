using System.Buffers.Binary;
using System.Text;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

internal static class ProtocolHostCapabilities
{
    internal const string AudioService = "modi.audio";
    internal const string AudioSend = "business.audio.send";
    internal const string AudioReceive = "business.audio.receive";
    internal const string AudioVersion = "0.1.0";
    internal const string CompanionService = "plugin.install-coordination";
    internal const string CompanionVersion = "0.1.0";
    internal const string CompanionPurpose = "companion.control";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal sealed record WireChannelSpec(string Service, string Version, string Purpose, byte Directions, bool Proposes);

    internal static WireChannelSpec ResolveWireChannel(CapabilityId purpose, ChannelId channel,
        ChannelFlowDirection direction, bool incoming, IReadOnlyList<ProvidedService> localCapabilities,
        IReadOnlyList<ProvidedService> peerCapabilities)
    {
        byte txMask = incoming ? (byte)2 : (byte)1;
        byte rxMask = incoming ? (byte)1 : (byte)2;
        if (purpose.Value == AudioSend)
        {
            if (channel.Value != "audio/primary" || direction != ChannelFlowDirection.SendOnly)
                throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_HOST");
            if (!localCapabilities.Any(item => item.CapabilityId.Value == AudioSend && item.ContractVersion == AudioVersion) ||
                !peerCapabilities.Any(item => item.CapabilityId.Value == AudioReceive && item.ContractVersion == AudioVersion))
                throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_CAPABILITY");
            return new(AudioService, AudioVersion, "audio.primary", txMask, Proposes: true);
        }

        if (purpose.Value == AudioReceive)
        {
            if (channel.Value != "audio/primary" || direction != ChannelFlowDirection.ReceiveOnly)
                throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_HOST");
            if (!localCapabilities.Any(item => item.CapabilityId.Value == AudioReceive && item.ContractVersion == AudioVersion))
                throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_CAPABILITY");
            return new(AudioService, AudioVersion, "audio.primary", rxMask, Proposes: false);
        }

        if (purpose.Value is AudioService or CompanionService)
            throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_RESERVED_NATIVE_SERVICE");

        var local = localCapabilities.SingleOrDefault(item => item.CapabilityId == purpose)
            ?? throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_CAPABILITY");
        byte wireDirections = direction switch
        {
            ChannelFlowDirection.SendOnly => txMask,
            ChannelFlowDirection.ReceiveOnly => rxMask,
            ChannelFlowDirection.Duplex => 3,
            _ => throw new ArgumentOutOfRangeException(nameof(direction)),
        };
        bool proposes = direction switch
        {
            ChannelFlowDirection.SendOnly => true,
            ChannelFlowDirection.ReceiveOnly => false,
            ChannelFlowDirection.Duplex => !incoming,
            _ => throw new ArgumentOutOfRangeException(nameof(direction)),
        };
        if (proposes && !peerCapabilities.Any(item => item.CapabilityId == purpose && item.ContractVersion == local.ContractVersion))
            throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_CAPABILITY");

        return new(purpose.Value, local.ContractVersion, channel.Value, wireDirections, proposes);
    }

    internal static byte[] Encode(IReadOnlyList<ProvidedService> capabilities, ulong revision, bool incoming)
    {
        if (capabilities.Any(item => item.CapabilityId.Value == AudioService))
            throw new ArgumentException("Reserved native audio service", nameof(capabilities));
        if (capabilities.Any(item => item.CapabilityId.Value == CompanionService && item.ContractVersion != CompanionVersion))
            throw new ArgumentException("Invalid native companion service version", nameof(capabilities));

        byte audioDirections = 0;
        bool hasCompanion = false;
        foreach (var capability in capabilities)
        {
            if (capability.CapabilityId.Value == CompanionService) hasCompanion = true;
            if (capability.ContractVersion != AudioVersion) continue;
            if (capability.CapabilityId.Value == AudioSend) audioDirections |= (byte)(incoming ? 2 : 1);
            if (capability.CapabilityId.Value == AudioReceive) audioDirections |= (byte)(incoming ? 1 : 2);
        }
        var entriesToWrite = capabilities.Select(item => (Name: item.CapabilityId.Value, Version: item.ContractVersion,
            Directions: item.CapabilityId.Value switch
            {
                AudioSend => (byte)(incoming ? 2 : 1),
                AudioReceive => (byte)(incoming ? 1 : 2),
                _ => (byte)3,
            })).ToList();
        if (audioDirections != 0) entriesToWrite.Add((AudioService, AudioVersion, audioDirections));
        if (!hasCompanion) entriesToWrite.Add((CompanionService, CompanionVersion, (byte)3));
        if (revision == 0 || entriesToWrite.Count > 64)
            throw new ArgumentException("Invalid native capability snapshot", nameof(capabilities));
        using var entries = new MemoryStream();
        using (var writer = new BinaryWriter(entries, Utf8, leaveOpen: true))
        {
            writer.Write((ushort)entriesToWrite.Count);
            string? previous = null;
            foreach (var capability in entriesToWrite.OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                string service = capability.Name;
                if (service == previous || !CapabilityId.TryParse(service, out _))
                    throw new ArgumentException("Invalid native capability ID", nameof(capabilities));
                WriteIdentifier(writer, service);
                WriteIdentifier(writer, capability.Version);
                writer.Write(capability.Directions);
                writer.Write((byte)1); // Reliable ordered.
                writer.Write(4096u);
                previous = service;
            }
        }
        var body = new byte[10 + entries.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(body, revision);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8), checked((ushort)entries.Length));
        entries.GetBuffer().AsSpan(0, (int)entries.Length).CopyTo(body.AsSpan(10));
        return body;
    }

    private static void WriteIdentifier(BinaryWriter writer, string value)
    {
        byte[] bytes = Utf8.GetBytes(value);
        if (bytes.Length is < 1 or > 128 || value.Any(char.IsControl))
            throw new ArgumentException("Invalid native capability identifier");
        writer.Write((ushort)bytes.Length);
        writer.Write(bytes);
    }
}
