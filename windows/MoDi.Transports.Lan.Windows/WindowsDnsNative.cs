using System.Runtime.InteropServices;

namespace MoDi.Transports.Lan.Windows;

/// <summary>Public windns.h ABI, SDK 10.0.26100.0. Not MoDi wire/protocol code.</summary>
internal static class WindowsDnsNative
{
    internal const uint Pending = 9506, Cancelled = 1223;
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate void Callback(uint status, nint context, nint result);
    [StructLayout(LayoutKind.Sequential)]
    internal struct Request { public uint Version, InterfaceIndex; public nint QueryName, Callback, Context; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct RecordHeader { public nint Next, Name; public ushort Type, DataLength; public uint Flags, Ttl, Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Instance { public nint Name, HostName, Ipv4, Ipv6; public ushort Port, Priority, Weight; public uint PropertyCount; public nint Keys, Values; public uint InterfaceIndex; }

    [DllImport("dnsapi.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern uint DnsServiceBrowse(ref Request request, nint cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern uint DnsServiceBrowseCancel(nint cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern uint DnsServiceResolve(ref Request request, nint cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern void DnsServiceFreeInstance(nint instance);
    [DllImport("dnsapi.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern void DnsRecordListFree(nint records, int freeType);
}
