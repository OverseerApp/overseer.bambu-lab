using Microsoft.Extensions.DependencyInjection;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;

namespace Overseer.BambuLabs;

public class BambuPluginConfiguration : IPluginConfiguration
{
  public void ConfigureServices(IServiceCollection services)
  {
    services.AddTransient<IMachineConfigurationProvider<BambuMachine>, BambuMachineConfigurationProvider>();
    services.AddTransient<IMachineProvider<BambuMachine>, BambuMachineProvider>();
  }
}
