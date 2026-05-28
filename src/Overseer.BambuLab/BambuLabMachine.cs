using System.Text.Json.Serialization;
using Overseer.Server.Integration.Machines;

namespace Overseer.BambuLab;

[MachineType("BambuLab")]
public record BambuLabMachine : Machine
{
  public BambuLabMachine() { }

  public BambuLabMachine(Machine? machine)
  {
    if (machine is not null)
    {
      MachineType = machine.MachineType;
      Id = machine.Id;
      Name = machine.Name;
      Disabled = machine.Disabled;
      WebcamUrl = machine.WebcamUrl;
      WebcamOrientation = machine.WebcamOrientation;
      Tools = machine.Tools;
      SortIndex = machine.SortIndex;
      Properties = machine.Properties;
    }
  }

  [MachineProperty(
    displayName: "IP Address",
    description: "The IP address of the Bambu Lab printer on your local network (e.g., 192.168.1.100).",
    isRequired: true,
    displayType: MachinePropertyDisplayType.SetupOnly
  )]
  public string? IpAddress
  {
    get => GetProperty<string?>(nameof(IpAddress));
    set => SetProperty(nameof(IpAddress), value ?? string.Empty);
  }

  [MachineProperty(
    displayName: "Serial Number",
    description: "The serial number of the printer, found in the printer's settings menu.",
    isRequired: true
  )]
  public string? Serial
  {
    get => GetProperty<string?>(nameof(Serial));
    set => SetProperty(nameof(Serial), value ?? string.Empty);
  }

  [MachineProperty(
    displayName: "Access Code",
    description: "The LAN access code, found in the printer's Network settings under LAN Mode.",
    isRequired: true,
    isSensitive: true
  )]
  public string? AccessCode
  {
    get => GetProperty<string?>(nameof(AccessCode));
    set => SetProperty(nameof(AccessCode), value ?? string.Empty);
  }

  [JsonIgnore]
  internal string? MqttHost => IpAddress;
}
