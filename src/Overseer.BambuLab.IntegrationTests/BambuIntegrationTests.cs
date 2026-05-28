using Overseer.Server.Integration.Machines;

namespace Overseer.BambuLab.IntegrationTests;

public class BambuIntegrationTests
{
  private BambuLabMachine CreateMachine()
  {
    var url = Environment.GetEnvironmentVariable("BAMBU_IP_ADDRESS");
    var serial = Environment.GetEnvironmentVariable("BAMBU_SERIAL");
    var accessCode = Environment.GetEnvironmentVariable("BAMBU_ACCESS_CODE");

    if (string.IsNullOrEmpty(url))
      throw new InvalidOperationException("BAMBU_IP_ADDRESS environment variable is not set.");

    if (string.IsNullOrEmpty(serial))
      throw new InvalidOperationException("BAMBU_SERIAL environment variable is not set.");

    if (string.IsNullOrEmpty(accessCode))
      throw new InvalidOperationException("BAMBU_ACCESS_CODE environment variable is not set.");

    return new BambuLabMachine
    {
      Id = 1,
      Name = "Test Bambu",
      IpAddress = url,
      Serial = serial,
      AccessCode = accessCode,
    };
  }

  private static async Task<MachineStatus> GetStatusAsync(BambuLabMachineProvider provider, BambuLabMachine machine)
  {
    var tcs = new TaskCompletionSource<MachineStatus>();

    provider.StatusUpdated += (s, e) =>
    {
      tcs.TrySetResult(e.Status);
    };

    provider.Start(1000, machine);

    var delayTask = Task.Delay(TimeSpan.FromSeconds(30));
    var completedTask = await Task.WhenAny(tcs.Task, delayTask);

    provider.Stop();

    if (completedTask == delayTask)
    {
      throw new TimeoutException("Timed out waiting for status update.");
    }

    return await tcs.Task;
  }

  [Fact]
  public async Task TestIdleState()
  {
    // Setup: Bambu Lab printer should be connected but not printing.
    var machine = CreateMachine();
    var provider = new BambuLabMachineProvider();

    var status = await GetStatusAsync(provider, machine);

    Assert.Equal(MachineState.Idle, status.State);
  }

  [Fact]
  public async Task TestPrintingState()
  {
    // Setup: Bambu Lab printer should be actively printing a job.
    var machine = CreateMachine();
    var provider = new BambuLabMachineProvider();

    var status = await GetStatusAsync(provider, machine);

    Assert.Equal(MachineState.Operational, status.State);
  }
}
