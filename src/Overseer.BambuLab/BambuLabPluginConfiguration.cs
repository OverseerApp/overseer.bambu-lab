using Microsoft.Extensions.DependencyInjection;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;

namespace Overseer.BambuLab;

public class BambuPluginConfiguration : IPluginConfiguration
{
  public void ConfigureServices(IServiceCollection services)
  {
    services.AddTransient<IMachineConfigurationProvider<BambuLabMachine>, BambuLabMachineConfigurationProvider>();
    services.AddTransient<IMachineProvider<BambuLabMachine>, BambuLabMachineProvider>();
  }
}
