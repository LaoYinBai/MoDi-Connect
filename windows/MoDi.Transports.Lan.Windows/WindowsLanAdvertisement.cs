using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace MoDi.Transports.Lan.Windows;

public enum LanAdvertisementState { New, Starting, Active, Closing, Closed, ReleaseFailed }

/// <summary>Owns exactly one DNS-SD registration. Caller must bind its real listener before advertising.
/// Local-link reachability text only; contains no peer identity, credential or protocol claim.</summary>
public sealed class WindowsLanAdvertisement : IAsyncDisposable
{
    internal delegate uint RegisterOperation(ref WindowsDnsNative.RegisterRequest request);
    private readonly RegisterOperation _register;
    private readonly object _gate = new();
    private readonly string _name, _host;
    private readonly IPAddress _address;
    private readonly ushort _port;
    private readonly uint _interfaceIndex;
    private readonly TaskCompletionSource _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _unregistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly WindowsDnsNative.Callback Callback = Completed;
    private static int _active;
    internal static int ActiveNativeRegistrations => Volatile.Read(ref _active);
    private GCHandle _root;
    private nint _original, _current, _ip;
    private WindowsDnsNative.RegisterRequest _request;
    private bool _deregistering, _registrationFailed;
    private Task? _closing;
    private LanAdvertisementState _state;
    public LanAdvertisementState State { get { lock (_gate) return _state; } }
    public WindowsLanAdvertisement(string serviceName, IPAddress address, int port, uint interfaceIndex)
        : this(serviceName, address, port, interfaceIndex, static (ref WindowsDnsNative.RegisterRequest request) => WindowsDnsNative.DnsServiceRegister(ref request, 0)) { }
    internal WindowsLanAdvertisement(string serviceName, IPAddress address, int port, uint interfaceIndex, RegisterOperation register)
    {
        _register = register;
        var hostName = Dns.GetHostName() + ".local"; // The platform owns A/AAAA for this host; an invented SRV target can never resolve.
        if (string.IsNullOrWhiteSpace(serviceName) || Encoding.UTF8.GetByteCount(serviceName) > 63 || serviceName.Any(c => char.IsControl(c) || c is '.' or '\\') ||
            string.IsNullOrWhiteSpace(hostName) || hostName.Length > 253 || !hostName.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || hostName.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.GetAddressBytes()[0] is 0 or >= 224 || port is < 1 or > 65535 || interfaceIndex == 0)
            throw new ArgumentException("Explicit local service, host, unicast IPv4 and bound port required");
        _name = serviceName + "._modi._udp.local"; _host = hostName; _address = address; _port = (ushort)port; _interfaceIndex = interfaceIndex;
    }
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException();
        lock (_gate)
        {
            if (_state != LanAdvertisementState.New) throw new InvalidOperationException("Advertisement cannot be reinitialized");
            _state = LanAdvertisementState.Starting;
            try
            {
                _ip = Marshal.AllocHGlobal(4); Marshal.Copy(_address.GetAddressBytes(), 0, _ip, 4);
                _original = WindowsDnsNative.DnsServiceConstructInstance(_name, _host, _ip, 0, _port, 0, 0, 0, 0, 0);
                if (_original == 0) throw new InvalidOperationException("DNS-SD instance allocation failed");
                _root = GCHandle.Alloc(this); Interlocked.Increment(ref _active);
                _request = new() { Version = 1, InterfaceIndex = _interfaceIndex, Instance = _original, Callback = Marshal.GetFunctionPointerForDelegate(Callback), Context = GCHandle.ToIntPtr(_root) };
                var status = _register(ref _request);
                if (status != WindowsDnsNative.Pending) throw new Win32Exception((int)status, "DNS-SD registration failed");
            }
            catch (Exception error) { _registrationFailed = true; Free(); _state = LanAdvertisementState.ReleaseFailed; _registered.TrySetException(error); }
        }
        await _registered.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate) if (_state != LanAdvertisementState.Active) throw new InvalidOperationException("Advertisement stopped during startup");
    }
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_closing != null) return new(_closing);
            if (_state == LanAdvertisementState.New) { _state = LanAdvertisementState.Closed; return new(_closing = Task.CompletedTask); }
            _state = LanAdvertisementState.Closing;
            return new(_closing = Task.Run(async () =>
            {
                try
                {
                    try { await _registered.Task.ConfigureAwait(false); }
                    catch
                    {
                        lock (_gate)
                        {
                            if (!_registrationFailed) throw; // Unknown terminal outcome still retains ownership.
                            Free(); _state = LanAdvertisementState.Closed;
                        }
                        return; // Start still failed; a terminal rejected registration leaves no registration to remove.
                    }
                    lock (_gate)
                    {
                        _deregistering = true; _request.Instance = _current != 0 ? _current : _original;
                        var status = WindowsDnsNative.DnsServiceDeRegister(ref _request, 0);
                        if (status != WindowsDnsNative.Pending) throw new Win32Exception((int)status, "DNS-SD deregistration failed; ownership retained");
                    }
                    await _unregistered.Task.ConfigureAwait(false);
                    lock (_gate) { Free(); _state = LanAdvertisementState.Closed; }
                }
                catch { lock (_gate) _state = LanAdvertisementState.ReleaseFailed; throw; }
            }));
        }
    }
    private void Free()
    {
        if (_current != 0 && _current != _original) WindowsDnsNative.DnsServiceFreeInstance(_current);
        if (_original != 0) WindowsDnsNative.DnsServiceFreeInstance(_original);
        if (_ip != 0) Marshal.FreeHGlobal(_ip);
        _current = _original = _ip = 0;
        if (_root.IsAllocated) { _root.Free(); Interlocked.Decrement(ref _active); }
    }
    private static void Completed(uint status, nint context, nint instance)
    {
        WindowsLanAdvertisement? owner = null;
        try
        {
            owner = (WindowsLanAdvertisement)GCHandle.FromIntPtr(context).Target!;
            lock (owner._gate)
            {
                if (owner._deregistering)
                {
                    if (instance != 0 && instance != owner._original && instance != owner._current) WindowsDnsNative.DnsServiceFreeInstance(instance);
                    if (status == 0) owner._unregistered.TrySetResult();
                    else owner._unregistered.TrySetException(new Win32Exception((int)status, "DNS-SD deregistration callback failed"));
                }
                else if (status == 0)
                {
                    owner._current = instance;
                    if (owner._state == LanAdvertisementState.Starting) owner._state = LanAdvertisementState.Active;
                    owner._registered.TrySetResult();
                }
                else
                {
                    if (instance != 0 && instance != owner._original) WindowsDnsNative.DnsServiceFreeInstance(instance);
                    owner._registrationFailed = true;
                    if (owner._state == LanAdvertisementState.Starting) owner._state = LanAdvertisementState.ReleaseFailed;
                    owner._registered.TrySetException(new Win32Exception((int)status, "DNS-SD registration callback failed"));
                }
            }
        }
        catch (Exception error)
        {
            // No exception may unwind through dnsapi's unmanaged callback boundary.
            if (owner != null) { if (owner._deregistering) owner._unregistered.TrySetException(error); else owner._registered.TrySetException(error); }
        }
    }
}
