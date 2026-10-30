using System.Threading.Channels;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;

namespace MoDi.Transports.Bluetooth.Windows;

/// <summary>Bounded passive WinRT listener. No pairing, adapter toggle or outbound connect.</summary>
public sealed class WindowsBluetoothAcceptServer : IBluetoothAcceptServer
{
    private readonly object _gate = new();
    private readonly Channel<BluetoothAcceptedStream> _accepted = Channel.CreateBounded<BluetoothAcceptedStream>(128);
    private readonly StreamSocketListener _listener = new();
    private readonly RfcommServiceProvider _provider;
    private bool _stopped;
    public WindowsBluetoothAcceptServer(Guid serviceId)
    {
        if (serviceId == Guid.Empty) throw new ArgumentException("Explicit service identity required", nameof(serviceId));
        _provider = RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(serviceId)).AsTask().GetAwaiter().GetResult();
        try
        {
            _listener.ConnectionReceived += Received;
            _listener.BindServiceNameAsync(_provider.ServiceId.AsString(), SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask().GetAwaiter().GetResult();
            _provider.StartAdvertising(_listener);
        }
        catch { _listener.ConnectionReceived -= Received; _listener.Dispose(); throw; }
    }
    private void Received(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
    {
        lock (_gate)
        {
            if (_stopped) { args.Socket.Dispose(); return; }
            try
            {
                // No hidden flush-on-dispose buffer after the native socket has been closed to unblock I/O.
                var child = new BluetoothAcceptedStream(new DuplexStream(args.Socket.InputStream.AsStreamForRead(0), args.Socket.OutputStream.AsStreamForWrite(0)), args.Socket);
                if (!_accepted.Writer.TryWrite(child)) { child.Handle.Dispose(); child.Stream.Dispose(); }
            }
            catch (Exception error) { args.Socket.Dispose(); _accepted.Writer.TryComplete(error); }
        }
    }
    public async Task<BluetoothAcceptedStream> AcceptAsync() => await _accepted.Reader.ReadAsync().ConfigureAwait(false);
    public void Stop()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true; _listener.ConnectionReceived -= Received;
            try { _provider.StopAdvertising(); }
            finally
            {
                _listener.Dispose(); _accepted.Writer.TryComplete();
                while (_accepted.Reader.TryRead(out var pending)) { pending.Handle.Dispose(); pending.Stream.Dispose(); }
            }
        }
    }
    private sealed class DuplexStream(Stream input, Stream output) : Stream
    {
        public override bool CanRead => input.CanRead;
        public override bool CanWrite => output.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => input.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { await output.WriteAsync(buffer, cancellationToken).ConfigureAwait(false); await output.FlushAsync(cancellationToken).ConfigureAwait(false); }
        public override void Flush() => output.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { input.Dispose(); output.Dispose(); } base.Dispose(disposing); }
    }
}
