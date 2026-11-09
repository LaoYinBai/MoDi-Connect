using MoDi.App.Contracts;
using MoDi.App.Contracts.Plugins;
using Xunit;
namespace MoDi.App.Contracts.Tests.Plugins;
public sealed class EditionMetadataTests
{
    [Fact] public void Optional_update_contract_is_host_control_in_every_edition() => Assert.True(typeof(IHostControl).IsAssignableFrom(typeof(IUpdateService)));
}
