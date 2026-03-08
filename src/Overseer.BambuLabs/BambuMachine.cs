using System.Text.Json.Serialization;
using Overseer.Server.Integration.Machines;

namespace Overseer.BambuLabs;

[MachineType("BambuLabs")]
public record BambuMachine : Machine
{
  public BambuMachine() { }

  public BambuMachine(Machine? machine)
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
  public string? Url
  {
    get => GetProperty<string?>(nameof(Url));
    set => SetProperty(nameof(Url), value ?? string.Empty);
  }

  [MachineProperty(
    displayName: "Serial Number",
    description: "The serial number of the printer, found in the printer's settings menu.",
    isRequired: true,
    displayType: MachinePropertyDisplayType.SetupOnly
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
    displayType: MachinePropertyDisplayType.SetupOnly
  )]
  public string? AccessCode
  {
    get => GetProperty<string?>(nameof(AccessCode));
    set => SetProperty(nameof(AccessCode), value ?? string.Empty);
  }

  /// <summary>
  /// The webcam URL must be provided by the user as it requires a proxy to access the RTSP stream.
  /// </summary>
  [MachineProperty(displayName: "Webcam URL", description: "Optional URL for the webcam stream. Requires a proxy to access the printer's RTSP stream.")]
  public override string? WebcamUrl
  {
    get => base.WebcamUrl;
    set => base.WebcamUrl = value;
  }

  [JsonIgnore]
  internal string? MqttHost => Url;
}
