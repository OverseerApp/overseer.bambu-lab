using System.Text.Json.Serialization;

namespace Overseer.BambuLab.Models;

public class Message
{
  [JsonPropertyName("print")]
  public Print? Print { get; set; }
}
