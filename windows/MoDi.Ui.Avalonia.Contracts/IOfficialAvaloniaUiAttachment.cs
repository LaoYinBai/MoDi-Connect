namespace MoDi.Ui.Avalonia;

/** Optional edition UI lifecycle hook; native host acknowledges update health before starting a new check. */
public interface IOfficialAvaloniaUiAttachment : IAvaloniaUiAttachment
{
    Task CheckForStartupUpdateAsync(CancellationToken cancellationToken);
}
