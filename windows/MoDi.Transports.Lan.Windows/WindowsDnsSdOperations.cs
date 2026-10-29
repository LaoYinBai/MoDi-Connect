using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace MoDi.Transports.Lan.Windows;

/// <summary>Owns public Windows DNS-SD queries, without a shared multicast socket or network-change handler.
/// The browse context remains rooted until ERROR_CANCELLED; resolve context until the completion callback.</summary>
public sealed class WindowsDnsSdOperations(uint interfaceIndex = 0) : ILanDnsSdOperations
{
    private static int _active;
    internal static int ActiveNativeOperations => Volatile.Read(ref _active);
    private static readonly WindowsDnsNative.Callback BrowseCallback = BrowseResult;
    private static readonly WindowsDnsNative.Callback ResolveCallback = ResolveResult;
    public IAsyncDisposable Browse(Action<LanDnsSdService> found, Action<Exception> failed)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException();
        return new BrowseLease(found, failed, interfaceIndex);
    }
    public Task<LanDnsSdEndpoint?> ResolveAsync(string name, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException();
        if (!LanDnsSdDiscovery.ValidName(name)) throw new ArgumentException("Exact local LAN service required");
        cancellationToken.ThrowIfCancellationRequested();
        return new ResolveQuery(name, interfaceIndex, cancellationToken).RunAsync();
    }
    private abstract class Query : IDisposable
    {
        internal readonly nint Name, Cancel, NativeRequest;
        internal GCHandle Root;
        private int _disposed;
        protected Query(string name)
        {
            Name = Marshal.StringToHGlobalUni(name); Cancel = Marshal.AllocHGlobal(nint.Size);
            NativeRequest = Marshal.AllocHGlobal(Marshal.SizeOf<WindowsDnsNative.Request>());
            Marshal.WriteIntPtr(Cancel, 0); Root = GCHandle.Alloc(this); Interlocked.Increment(ref _active);
        }
        internal nint Request(WindowsDnsNative.Callback callback, uint interfaceIndex)
        {
            Marshal.StructureToPtr(new WindowsDnsNative.Request { Version = 1, InterfaceIndex = interfaceIndex, QueryName = Name,
                Callback = Marshal.GetFunctionPointerForDelegate(callback), Context = GCHandle.ToIntPtr(Root) }, NativeRequest, false);
            return NativeRequest;
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Marshal.FreeHGlobal(Name); Marshal.FreeHGlobal(Cancel); Marshal.FreeHGlobal(NativeRequest); Root.Free(); Interlocked.Decrement(ref _active);
        }
    }
    private sealed class BrowseLease : Query, IAsyncDisposable
    {
        private readonly object _gate = new();
        internal readonly Action<LanDnsSdService> Found;
        internal readonly Action<Exception> Failed;
        internal readonly TaskCompletionSource Terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _closing;
        internal BrowseLease(Action<LanDnsSdService> found, Action<Exception> failed, uint interfaceIndex) : base("_modi._udp.local")
        {
            Found = found; Failed = failed;
            try { var status = WindowsDnsNative.DnsServiceBrowse(Request(BrowseCallback, interfaceIndex), Cancel); if (status != WindowsDnsNative.Pending) throw new Win32Exception((int)status, "DNS-SD browse failed"); }
            catch { Dispose(); throw; }
        }
        internal void Receive(uint status, nint records)
        {
            lock (_gate)
            {
                if (status == WindowsDnsNative.Cancelled) { Terminal.TrySetResult(); return; }
                if (status != 0) { Failed(new Win32Exception((int)status, "DNS-SD browse error")); return; }
                if (Terminal.Task.IsCompleted) return;
                var current = records;
                for (var count = 0; current != 0 && count < 512; count++)
                {
                    var record = Marshal.PtrToStructure<WindowsDnsNative.RecordHeader>(current);
                    if (record.Type == 12 && record.DataLength >= nint.Size &&
                        string.Equals(Marshal.PtrToStringUni(record.Name)?.TrimEnd('.'), "_modi._udp.local", StringComparison.OrdinalIgnoreCase))
                    {
                        var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(current + Marshal.SizeOf<WindowsDnsNative.RecordHeader>()))?.TrimEnd('.');
                        if (LanDnsSdDiscovery.ValidName(name)) Found(new(name!, TimeSpan.FromSeconds(record.Ttl)));
                    }
                    current = record.Next;
                }
            }
        }
        public ValueTask DisposeAsync()
        {
            lock (_gate) return new(_closing ??= Task.Run(async () =>
            {
                var status = WindowsDnsNative.DnsServiceBrowseCancel(Cancel);
                if (status != 0 && !Terminal.Task.IsCompleted) throw new Win32Exception((int)status, "DNS-SD cancellation failed; native context retained");
                await Terminal.Task.ConfigureAwait(false);
                lock (_gate) Dispose();
            }));
        }
    }
    private sealed class ResolveQuery(string name, uint interfaceIndex, CancellationToken cancellationToken) : Query(name)
    {
        internal readonly TaskCompletionSource<LanDnsSdEndpoint?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken Cancellation => cancellationToken;
        internal async Task<LanDnsSdEndpoint?> RunAsync()
        {
            CancellationTokenRegistration registration = default;
            try
            {
                var status = WindowsDnsNative.DnsServiceResolve(Request(ResolveCallback, interfaceIndex), Cancel);
                if (status != WindowsDnsNative.Pending) throw new Win32Exception((int)status, "DNS-SD resolution failed");
                registration = cancellationToken.Register(() =>
                {
                    if (Result.Task.IsCompleted) return;
                    var status = WindowsDnsNative.DnsServiceResolveCancel(Cancel);
                    if (status != 0 && !Result.Task.IsCompleted)
                        System.Diagnostics.Trace.TraceWarning("LAN DNS-SD resolve cancel failed ({0}); retaining native context until terminal", status);
                });
                return await Result.Task.ConfigureAwait(false);
            }
            finally { registration.Dispose(); Dispose(); }
        }
    }
    private static void BrowseResult(uint status, nint context, nint records)
    {
        BrowseLease? query = null;
        try { query = (BrowseLease)GCHandle.FromIntPtr(context).Target!; query.Receive(status, records); }
        catch (Exception error) { try { query?.Failed(error); } catch { /* Never unwind managed code through a native callback. */ } }
        finally { if (records != 0) WindowsDnsNative.DnsRecordListFree(records, 1); }
    }
    private static void ResolveResult(uint status, nint context, nint instance)
    {
        ResolveQuery? query = null; LanDnsSdEndpoint? result = null; Exception? failure = null;
        try
        {
            query = (ResolveQuery)GCHandle.FromIntPtr(context).Target!;
            if (status != 0) failure = new Win32Exception((int)status, "DNS-SD resolution failed");
            else if (instance != 0)
            {
                var value = Marshal.PtrToStructure<WindowsDnsNative.Instance>(instance);
                if (value.Ipv4 != 0 && value.Port != 0 && string.Equals(Marshal.PtrToStringUni(value.Name)?.TrimEnd('.'), Marshal.PtrToStringUni(query.Name), StringComparison.OrdinalIgnoreCase))
                { var bytes = new byte[4]; Marshal.Copy(value.Ipv4, bytes, 0, 4); result = new(new IPAddress(bytes), value.Port); }
            }
        }
        catch (Exception error) { failure = error; }
        finally { if (instance != 0) WindowsDnsNative.DnsServiceFreeInstance(instance); }
        if (status == WindowsDnsNative.Cancelled && query?.Cancellation.IsCancellationRequested == true) query.Result.TrySetCanceled(query.Cancellation);
        else if (failure != null) query?.Result.TrySetException(failure); else query?.Result.TrySetResult(result);
    }
}
