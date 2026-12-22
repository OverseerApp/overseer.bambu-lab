using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Timers;
using MQTTnet;
using Overseer.BambuLab.Models;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;
using Timer = System.Timers.Timer;

namespace Overseer.BambuLab;

public sealed class BambuLabMachineProvider(IPluginLogger log) : IMachineProvider
{
  readonly IPluginLogger _log = log;

  const string MqttUsername = "bblp";
  const int MqttPort = 8883;
  const string DefaultSequenceId = "0";
  const int MinutesToSeconds = 60;
  const int BedHeaterIndex = 0;
  const int NozzleHeaterIndex = 1;
  const int MaxConnectionAttempts = 5;

  BambuLabMachine? _machine;
  IMqttClient? _mqttClient;
  Timer? _timer;

  // Owns deduplication, delivery order, and retry for every status this provider emits. Publishing
  // straight to the sink from both OnMessage and the disconnect path could not be made safe with
  // _statusLock: a lock cannot span the await on the sink, so a slow publication resumed after a newer
  // one and wrote Offline over a live status, suppressing the next disconnect notification.
  MachineStatusPublisher? _publisher;
  IMachineStatusSink? _sink;
  volatile bool _stopped = true;

  readonly SemaphoreSlim _semaphore = new(1, 1);

  // Serializes the whole reconnect operation (cleanup, backoff delay and connect) so overlapping
  // timer ticks cannot reconnect independently and defeat the backoff.
  readonly SemaphoreSlim _reconnectGate = new(1, 1);

  // Cancelled as soon as shutdown is committed, so a reconnect sleeping on its backoff delay releases
  // the gate promptly instead of making StopAsync wait out the retry window.
  CancellationTokenSource? _lifetimeCts;

  // Backoff delays observe this so stopping an offline printer does not have to wait out a retry delay.
  CancellationToken LifetimeToken => _lifetimeCts?.Token ?? CancellationToken.None;

  volatile bool _isConnecting = false;
  int _connectionAttempts = 0;
  DateTime? _lastConnectionAttempt;
  readonly TimeSpan _backoffResetTime = TimeSpan.FromMinutes(5);

  public string MachineType => "BambuLab";

  public ValueTask PauseJobAsync(CancellationToken cancellationToken = default) =>
    new(SendPrintCommand(new { sequence_id = DefaultSequenceId, command = "pause" }, cancellationToken));

  public ValueTask ResumeJobAsync(CancellationToken cancellationToken = default) =>
    new(SendPrintCommand(new { sequence_id = DefaultSequenceId, command = "resume" }, cancellationToken));

  public ValueTask CancelJobAsync(CancellationToken cancellationToken = default) =>
    new(SendPrintCommand(new { sequence_id = DefaultSequenceId, command = "stop" }, cancellationToken));

  public async ValueTask StartAsync(Machine machine, int intervalMs, IMachineStatusSink sink, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(machine);
    ArgumentNullException.ThrowIfNull(sink);

    await StopAsync(cancellationToken);
    cancellationToken.ThrowIfCancellationRequested();

    _machine = machine as BambuLabMachine ?? new BambuLabMachine(machine);
    _sink = sink;
    _connectionAttempts = 0;
    _lastConnectionAttempt = null;
    _isConnecting = false;

    // Cancel and dispose any previous session's source so a restart cannot leak it or let a stale
    // backoff delay outlive the session that started it.
    _lifetimeCts?.Cancel();
    _lifetimeCts?.Dispose();
    _lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

    // Fresh publisher per session so a restart does not suppress its first status as a duplicate of the
    // previous session's last one. The lazy selector drops a publication racing teardown, but on its own
    // it cannot retire this publisher: StartAsync overwrites _sink and clears _stopped, so a callback
    // dispatched before StopAsync would resolve the *new* session's sink. The session token makes this
    // publisher permanently dead once its session is cancelled, and the generation lets a disconnect
    // callback tell that its connection has already been replaced.
    var publisher = new MachineStatusPublisher(() => _stopped ? null : _sink, LifetimeToken, machine.Id, _log);
    _publisher = publisher;

    // Clear the stopped flag before connecting; Connect() returns immediately while it is set, which
    // would otherwise delay the first connection until the timer fired.
    _stopped = false;

    StopTimer();
    _timer = new Timer(intervalMs) { AutoReset = true };
    // Bind the tick to this session's publisher rather than letting it read the field when it runs: a
    // tick already in flight when StopAsync returns would otherwise act on the replacement session.
    _timer.Elapsed += (_, _) => OnTimerElapsed(publisher);
    _timer.Start();

    // Start the initial connection through the same gate the reconnects use, so StopAsync can wait
    // for it to finish instead of racing it and having it install a client after shutdown returned.
    _ = Task.Run(async () =>
    {
      await _reconnectGate.WaitAsync();
      try
      {
        if (_stopped)
          return;

        await Connect();
      }
      finally
      {
        _reconnectGate.Release();
      }
    });
  }

  public async ValueTask StopAsync(CancellationToken cancellationToken = default)
  {
    if (_stopped)
      return;

    _stopped = true;
    StopTimer();

    // Commit shutdown before waiting so a reconnect holding the gate abandons its backoff delay and
    // releases it promptly, rather than making the wait last out the retry window.
    _lifetimeCts?.Cancel();

    // Let in-flight publications unwind before dropping the sink. Bounded, because a sink that ignores
    // cancellation must not be able to stall a monitoring restart.
    if (_publisher is not null)
    {
      using var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
      try
      {
        await _publisher.DrainAsync(drainTimeout.Token);
      }
      catch (OperationCanceledException)
      {
        _log.Warn("Timed out waiting for Bambu Lab status publications to finish");
      }
    }

    // Wait for an in-flight connect before cleaning up, otherwise it can install a live client after
    // this returns and a later stop would leave it running. The wait itself is not cancellable: once
    // shutdown is committed the client must be disposed even if the caller's token fires.
    await _reconnectGate.WaitAsync(CancellationToken.None);
    try
    {
      await DisconnectAndCleanup();
    }
    finally
    {
      _reconnectGate.Release();
      _lifetimeCts?.Dispose();
      _lifetimeCts = null;
      _publisher = null;
      _sink = null;
    }
  }

  public async ValueTask DisposeAsync() => await StopAsync();

  void StopTimer()
  {
    if (_timer is null)
      return;

    // Disposing is enough to stop the callback: the handler is a closure over this session's publisher,
    // so there is no method group to subtract, and a disposed timer raises no further ticks.
    _timer.Dispose();
    _timer = null;
  }

  async void OnTimerElapsed(MachineStatusPublisher publisher)
  {
    try
    {
      await SafeTimerTick(publisher);
    }
    catch (Exception ex)
    {
      // This callback is the one place an exception could still escape into the host, so swallow it
      // and let the next tick retry.
      _log.Error("BambuLab timer tick failed", ex);
    }
  }

  async Task SafeTimerTick(MachineStatusPublisher publisher)
  {
    // A tick that lands after this session was retired must not act on whatever session replaced it.
    if (_stopped || publisher.IsSessionDead)
      return;

    bool shouldReconnect = false;
    await _semaphore.WaitAsync();
    try
    {
      shouldReconnect = _mqttClient == null || !_mqttClient.IsConnected;
    }
    finally
    {
      _semaphore.Release();
    }

    // Retry a status the sink never accepted. While disconnected this is the only thing that will ever
    // deliver it: no new status is produced, so a failed Offline would otherwise leave the host showing
    // the printer as online for the whole outage.
    if (publisher is { NeedsRetry: true })
      await publisher.RepublishAsync(LifetimeToken);

    if (shouldReconnect)
    {
      // Hold the gate across cleanup, the backoff delay and the connect so a second tick cannot
      // start a competing reconnect while this one is sleeping.
      if (!await _reconnectGate.WaitAsync(0))
        return;

      try
      {
        if (_stopped)
          return;

        await DisconnectAndCleanup();
        await ConnectWithBackoff();
      }
      finally
      {
        _reconnectGate.Release();
      }

      return;
    }

    // Since updates are pushed via MQTT, only act once nothing has reached the sink within the interval.
    // Paced from TimeSinceLastDelivery rather than from the arrival of a frame: PublishAsync suppresses a
    // status equal to the last one delivered, so a printer pushing byte-identical frames faster than
    // the interval would keep postponing the keep-alive forever and the host would stop seeing the
    // machine as online. The clock is monotonic so a backward clock adjustment cannot stall it.
    var intervalMs = _timer?.Interval ?? 0;
    if (publisher.TimeSinceLastDelivery is { } elapsed && elapsed.TotalMilliseconds < intervalMs)
      return;

    // Quiet for a full interval while connected: re-emit the last status so the host keeps seeing the
    // machine as online even when the printer's next push is byte-identical. PublishAsync would suppress
    // an unchanged snapshot, so the keep-alive goes through RefreshAsync, matching the other providers.
    // A machine that is genuinely idle must stay online; only a real disconnect moves it to Offline.
    if (publisher.LastPublished is { State: not MachineState.Offline }
      && _mqttClient is { IsConnected: true })
    {
      await publisher.RefreshAsync(LifetimeToken);
    }

    await _semaphore.WaitAsync();
    try
    {
      if (_mqttClient != null && _mqttClient.IsConnected)
      {
        var client = _mqttClient;
        _ = Task.Run(async () =>
        {
          try
          {
            await client.PublishAsync(
              new MqttApplicationMessageBuilder()
                .WithTopic($"device/{_machine!.Serial}/request")
                .WithPayload(JsonSerializer.SerializeToUtf8Bytes(new { pushing = new { command = "pushall" } }))
                .Build()
            );
          }
          catch (Exception ex)
          {
            _log.Warn($"Failed to send pushall command: {ex.Message}");
          }
        });
      }
    }
    finally
    {
      _semaphore.Release();
    }
  }

  async Task Connect()
  {
    if (_stopped)
      return;

    await _semaphore.WaitAsync();
    try
    {
      if (_mqttClient != null || _isConnecting)
        return;

      _isConnecting = true;
      _lastConnectionAttempt = DateTime.UtcNow;
    }
    finally
    {
      _semaphore.Release();
    }

    IMqttClient? newClient = null;
    try
    {
      var mqttFactory = new MqttClientFactory();
      newClient = mqttFactory.CreateMqttClient();
      var mqttClientOptions = new MqttClientOptionsBuilder()
        .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V311)
        .WithCredentials(MqttUsername, _machine!.AccessCode)
        .WithTlsOptions(options =>
          options.UseTls().WithCertificateValidationHandler(args => args.Certificate?.Issuer.Contains("BBL Technologies Co., Ltd") ?? false)
        )
        .WithTcpServer(_machine.MqttHost, MqttPort)
        .WithCleanSession()
        .Build();

      newClient.ApplicationMessageReceivedAsync += OnMessage;
      // Bound to this client instance so the disconnect callback can tell whether the connection it
      // describes is still the current one.
      newClient.DisconnectedAsync += args => OnDisconnected(newClient, args);

      var result = await newClient.ConnectAsync(mqttClientOptions);
      if (result.ResultCode != MqttClientConnectResultCode.Success)
      {
        _log.Error($"Failed to connect to MQTT server: {result.ResultCode}");
        newClient?.Dispose();
        // No client is installed, so nothing can have superseded this failure.
        await PublishOfflineAsync(disconnectedClient: null);
        return;
      }

      await newClient.SubscribeAsync($"device/{_machine.Serial}/report");

      await _semaphore.WaitAsync();
      try
      {
        // Stop may have run while this method was awaiting. Installing the client now would leave a
        // live connection behind, because shutdown already completed and later stops return early.
        if (_stopped)
        {
          _isConnecting = false;
          newClient.Dispose();
          return;
        }

        _mqttClient = newClient;
        _connectionAttempts = 0;
      }
      finally
      {
        _semaphore.Release();
      }

      _log.Info("Successfully connected to Bambu Lab printer");
    }
    catch (Exception ex)
    {
      if (!_stopped)
      {
        _log.Error("Error connecting to Bambu Lab printer", ex);
        await PublishOfflineAsync(disconnectedClient: null);
      }

      newClient?.Dispose();
    }
    finally
    {
      await _semaphore.WaitAsync();
      try
      {
        _isConnecting = false;
      }
      finally
      {
        _semaphore.Release();
      }
    }
  }

  // Sleeps for the backoff period but returns early if the provider stops. Callers hold the reconnect
  // gate, so an uninterruptible sleep here would stall StopAsync for the whole delay.
  async Task<bool> DelayUntilStopped(TimeSpan delay)
  {
    try
    {
      await Task.Delay(delay, LifetimeToken);
      return true;
    }
    catch (OperationCanceledException)
    {
      return false;
    }
  }

  async Task ConnectWithBackoff()
  {
    // Callers hold _reconnectGate, so the attempt counter and the backoff delay are exclusive.
    if (_lastConnectionAttempt.HasValue && DateTime.UtcNow - _lastConnectionAttempt.Value > _backoffResetTime)
    {
      _log.Info("Resetting connection attempts after backoff period");
      _connectionAttempts = 0;
    }

    if (_connectionAttempts >= MaxConnectionAttempts)
    {
      _log.Warn($"Max connection attempts ({MaxConnectionAttempts}) reached. Waiting before retry.");
      if (!await DelayUntilStopped(TimeSpan.FromMinutes(2)))
        return;

      _connectionAttempts = 0;
      await Connect();
      return;
    }

    var delay = Math.Min(1000 * Math.Pow(2, _connectionAttempts), 30000);
    if (_connectionAttempts > 0)
    {
      _log.Info($"Waiting {delay}ms before connection attempt {_connectionAttempts + 1}");
      if (!await DelayUntilStopped(TimeSpan.FromMilliseconds(delay)))
        return;
    }

    _connectionAttempts++;
    await Connect();
  }

  async Task OnDisconnected(IMqttClient client, MqttClientDisconnectedEventArgs args)
  {
    if (!_stopped)
    {
      _log.Warn($"MQTT client disconnected: {args.Reason}");
      await PublishOfflineAsync(client);
    }
  }

  /// <param name="disconnectedClient">
  /// The client the disconnect belongs to, or <see langword="null"/> when a connection attempt failed
  /// before any client was installed. A callback for a retired client must not publish: while it was
  /// draining, a timer tick may already have reconnected and delivered a live status, and queuing
  /// Offline after it would leave the host showing a connected printer as offline.
  /// </param>
  async Task PublishOfflineAsync(IMqttClient? disconnectedClient = null)
  {
    var publisher = _publisher;
    if (_machine is null || _stopped || publisher is null)
      return;

    // Drain first: a status captured before the disconnect may still be in flight, and delivering it
    // after Offline would leave the host showing a disconnected printer as live. Bounded, because this
    // runs on the MQTT disconnect callback and a stuck sink must not wedge it.
    using (var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
    {
      try
      {
        await publisher.DrainAsync(drainTimeout.Token);
      }
      catch (OperationCanceledException)
      {
      }
    }

    // Re-check after draining: the drain is exactly the window in which a reconnect can land. A null
    // _mqttClient means the client was torn down but nothing replaced it, so the machine really is
    // offline and the status is still owed.
    if (_mqttClient is { } current && !ReferenceEquals(current, disconnectedClient))
      return;

    await publisher.PublishOfflineAsync(LifetimeToken);
  }

  async Task OnMessage(MqttApplicationMessageReceivedEventArgs args)
  {
    try
    {
      var payload = args.ApplicationMessage.Payload;
      var json = Encoding.UTF8.GetString(payload.IsSingleSegment ? payload.First.Span : (ReadOnlySpan<byte>)payload.ToArray()).TrimEnd('\0');

      var message = JsonSerializer.Deserialize<Message>(json);
      if (message?.Print?.GCodeState == null)
        return;

      var status = new MachineStatus
      {
        MachineId = _machine!.Id,
        State = message.Print.GCodeState switch
        {
          "RUNNING" => MachineState.Operational,
          "PREPARING" => MachineState.Operational,
          "PAUSE" => MachineState.Paused,
          "FINISH" => MachineState.Idle,
          "FAILED" => MachineState.Idle,
          _ => MachineState.Idle,
        },
        Temperatures = new()
        {
          {
            BedHeaterIndex,
            new MachineTemperatureStatus
            {
              HeaterIndex = BedHeaterIndex,
              Actual = message.Print.BedTemperature,
              Target = message.Print.BedTargetTemperature,
            }
          },
          {
            NozzleHeaterIndex,
            new MachineTemperatureStatus
            {
              HeaterIndex = NozzleHeaterIndex,
              Actual = message.Print.NozzleTemperature,
              Target = message.Print.NozzleTargetTemperature,
            }
          },
        },
      };

      if (status.State != MachineState.Idle)
      {
        var progress = message.Print.Progress;
        var estimatedTimeRemaining = message.Print.RemainingTime * MinutesToSeconds;
        int elapsedJobTime;

        if (progress > 0 && progress < 100)
        {
          var total = (int)(estimatedTimeRemaining / (1 - progress / 100.0));
          elapsedJobTime = Math.Max(0, total - estimatedTimeRemaining);
        }
        else
        {
          elapsedJobTime = 0;
        }

        status = status with
        {
          Progress = progress,
          EstimatedTimeRemaining = estimatedTimeRemaining,
          ElapsedJobTime = elapsedJobTime,
        };
      }

      var publisher = _publisher;
      if (publisher is null)
        return;

      try
      {
        // Lifetime token, not the connection's: a sink applying backpressure must be releasable by
        // StopAsync, and a token cancelled only on disconnect would let this await outlive shutdown.
        await publisher.PublishAsync(status, LifetimeToken);
      }
      catch (Exception ex)
      {
        // A failed publish must not break the MQTT handler; the timer retries it.
        _log.Warn($"Failed to publish Bambu Lab status: {ex.Message}");
      }
    }
    catch (JsonException ex)
    {
      _log.Warn($"Failed to deserialize MQTT message: {ex.Message}");
    }
    catch (Exception ex)
    {
      _log.Error("Error processing MQTT message", ex);
    }
  }

  async Task SendPrintCommand(object command, CancellationToken cancellationToken = default)
  {
    IMqttClient? client;
    await _semaphore.WaitAsync(cancellationToken);
    try
    {
      client = _mqttClient;
    }
    finally
    {
      _semaphore.Release();
    }

    if (client == null || !client.IsConnected)
      throw new InvalidOperationException($"{MachineType} is not connected; print command was not sent.");

    try
    {
      await client.PublishAsync(
        new MqttApplicationMessageBuilder()
          .WithTopic($"device/{_machine!.Serial}/request")
          .WithPayload(JsonSerializer.SerializeToUtf8Bytes(new { print = command }))
          .Build(),
        cancellationToken
      );
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch (Exception ex)
    {
      _log.Warn($"Failed to send print command: {ex.Message}");
      throw new InvalidOperationException($"Failed to send print command to {MachineType}.", ex);
    }
  }

  async Task DisconnectAndCleanup()
  {
    IMqttClient? clientToDispose;
    await _semaphore.WaitAsync();
    try
    {
      clientToDispose = _mqttClient;
      _mqttClient = null;
    }
    finally
    {
      _semaphore.Release();
    }

    if (clientToDispose != null)
    {
      try
      {
        if (clientToDispose.IsConnected)
        {
          await clientToDispose.DisconnectAsync();
        }
      }
      catch (Exception ex)
      {
        _log.Warn($"Error during MQTT disconnect: {ex.Message}");
      }
      finally
      {
        try
        {
          clientToDispose.Dispose();
        }
        catch (Exception ex)
        {
          _log.Warn($"Error disposing MQTT client: {ex.Message}");
        }
      }
    }
  }
}
