namespace MoDi.App.Contracts.Plugins;

/// <summary>
/// Host-created context for exactly one business instance/generation. Neither load-wide resources
/// nor another business's service resolver is exposed. Local work requires no Session/Channel.
/// </summary>
public interface IBusinessContext
{
    BusinessInstanceRequest Request { get; }
    IResourceScope Resources { get; }
    IServiceResolver Services { get; }
}
