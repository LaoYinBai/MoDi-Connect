namespace MoDi.App.Contracts;

public interface IUpdateService : IStateSource<UpdateSnapshot>, MoDi.App.Contracts.Plugins.IHostControl
{
    Task<OperationResult> SetChannelAsync(UpdateChannel channel, CancellationToken cancellationToken);
    Task<OperationResult> CheckAsync(CancellationToken cancellationToken);
    Task<OperationResult> CheckStartupAsync(CancellationToken cancellationToken);
    Task<OperationResult> ApplyAsync(CancellationToken cancellationToken);
    Task<OperationResult> RestartAsync(CancellationToken cancellationToken);
    Task<OperationResult> RollbackAsync(CancellationToken cancellationToken);
    Task<OperationResult> OpenCommunityWebsiteAsync(CancellationToken cancellationToken);
    Task<OperationResult> SkipAvailableAsync(CancellationToken cancellationToken);
}
