namespace MoDi.App.Contracts.Plugins;

/// <summary>Trusted native composition profile only. A marker never grants authority; these
/// contracts cannot be published/acquired as ordinary plugin services, including derived interfaces.</summary>
public interface IHostControl { }
