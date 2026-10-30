namespace MoDi.Transports.Bluetooth;

/// <summary>Platform port, not SDK. Stop must interrupt owned accept; pairing is never inferred identity.</summary>
public interface IBluetoothAcceptServer
{
    Task<BluetoothAcceptedStream> AcceptAsync();
    void Stop();
}

public sealed record BluetoothAcceptedStream(Stream Stream, IDisposable Handle);
