namespace MoDi.Transports.Usb.Windows;
internal interface IUsbAdbRuntime : IAsyncDisposable
{
    Task EnsureReadyAsync(CancellationToken token);
}
