namespace MoDi.Protocol.Adapter;

/// <summary>Converts a native QR consumption request into a receipt from its local invitation owner.</summary>
internal sealed class ProtocolHostQrConsumption(
    ProtocolHostIo io, Func<ProtocolHostPairingRequest, CancellationToken, Task<bool>> consume)
{
    internal static bool IsConsume(ReadOnlySpan<byte> output) => ProtocolHostPairingMaterial.Matches(output, 1, 2);

    internal async Task<ProtocolHostReceipt> CompleteAsync(byte[] output, ulong now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = ProtocolHostPairingMaterial.Read(io, output, 1, 2);
        bool accepted = now < request.DeadlineUs && await consume(request, token).ConfigureAwait(false);
        return new(ProtocolHostPairingMaterial.Reply(io, request.Operation, 1, [accepted ? (byte)1 : (byte)0]));
    }
}
