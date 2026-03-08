using System.Text.Json.Serialization;

namespace Overseer.BambuLabs.Models;

public class Message
{
  [JsonPropertyName("print")]
  public Print? Print { get; set; }
}
