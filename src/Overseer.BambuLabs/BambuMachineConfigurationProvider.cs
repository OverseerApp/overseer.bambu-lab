using Overseer.Server.Integration.Common;
using Overseer.Server.Integration.Machines;

namespace Overseer.BambuLabs;

public class BambuMachineConfigurationProvider : IMachineConfigurationProvider<BambuMachine>
{
  public Task<BambuMachine> Configure(Machine machine)
  {
    var updatedMachine = new BambuMachine(machine);

    if (string.IsNullOrWhiteSpace(updatedMachine.Url))
    {
      throw new OverseerException("invalid_request", "The IP address is required.");
    }

    if (string.IsNullOrWhiteSpace(updatedMachine.Serial))
    {
      throw new OverseerException("invalid_request", "The serial number is required.");
    }

    if (string.IsNullOrWhiteSpace(updatedMachine.AccessCode))
    {
      throw new OverseerException("invalid_request", "The access code is required.");
    }

    // One bed heater (index 0), one nozzle heater (index 1), and one extruder (index 0)
    updatedMachine.Tools =
    [
      new MachineTool(MachineToolType.Heater, 0, "bed"),
      new MachineTool(MachineToolType.Heater, 1),
      new MachineTool(MachineToolType.Extruder, 0),
    ];

    return Task.FromResult(updatedMachine);
  }
}
