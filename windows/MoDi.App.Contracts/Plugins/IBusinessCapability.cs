namespace MoDi.App.Contracts.Plugins;

/// <summary>Optional versioned business contract publication. Describes implemented capability, not current
/// device permission, remote readiness, an active business instance or a Channel grant.</summary>
public interface IBusinessCapability { ProvidedService GetContract(); }
