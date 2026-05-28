using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Timers;
using log4net;
using MQTTnet;
using Overseer.BambuLab.Models;
using Overseer.Server.Integration.Machines;
using Timer = System.Timers.Timer;

namespace Overseer.BambuLab;

public sealed class BambuLabMachineProvider : IMachineProvider<BambuLabMachine>
{
  static readonly ILog Log = LogManager.GetLogger(typeof(BambuLabMachineProvider));

  const string MqttUsername = "bblp";
  const int MqttPort = 8883;
  const string DefaultSequenceId = "0";
  const int MinutesToSeconds = 60;
  const int BedHeaterIndex = 0;
  const int NozzleHeaterIndex = 1;
  const int MaxConnectionAttempts = 5;

  public event EventHandler<MachineStatusEventArgs>? StatusUpdated;

  BambuLabMachine? _machine;
  IMqttClient? _mqttClient;
  Timer? _timer;
  DateTime? _lastStatusUpdate;

  readonly SemaphoreSlim _semaphore = new(1, 1);
  volatile bool _isConnecting = false;
  int _connectionAttempts = 0;
  DateTime? _lastConnectionAttempt;
  readonly TimeSpan _backoffResetTime = TimeSpan.FromMinutes(5);

  public Task PauseJob() => SendPrintCommand(new { sequence_id = DefaultSequenceId, command = "pause" });

  public Task ResumeJob() => SendPrintCommand(new { sequence_id = DefaultSequenceId, command = "resume" });

  public Task CancelJob() => SendPrintCommand(new { sequence_id = DefaultSequenceId, command = "stop" });

  public void Start<TMachine>(int interval, TMachine machine)
    where TMachine : Machine, new()
  {
    _machine = machine as BambuLabMachine ?? new BambuLabMachine(machine);
    _connectionAttempts = 0;
    _lastStatusUpdate = null;
    _lastConnectionAttempt = null;
    _isConnecting = false;

    Task.Run(Connect);

    _timer?.Dispose();
    _timer = new Timer(interval);
    _timer.Elapsed += OnTimerElapsed;
    _timer.AutoReset = true;
    _timer.Start();
  }

  public void Stop()
  {
    _timer?.Stop();
    _timer?.Dispose();
    _timer = null;

    Task.Run(async () => await DisconnectAndCleanup());
  }

  async void OnTimerElapsed(object? sender, ElapsedEventArgs e)
  {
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

    if (shouldReconnect && !_isConnecting)
    {
      await DisconnectAndCleanup();
      await ConnectWithBackoff();
      return;
    }

    // Since updates are pushed via MQTT, only request a full update if none have arrived within the interval
    if (_lastStatusUpdate.HasValue && DateTime.UtcNow.Subtract(_lastStatusUpdate.Value).TotalMilliseconds < (_timer?.Interval ?? 0))
      return;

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
            Log.Warn("Failed to send pushall command", ex);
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
      newClient.DisconnectedAsync += OnDisconnected;

      var result = await newClient.ConnectAsync(mqttClientOptions);
      if (result.ResultCode != MqttClientConnectResultCode.Success)
      {
        Log.Error($"Failed to connect to MQTT server: {result.ResultCode}");
        newClient?.Dispose();
        return;
      }

      await newClient.SubscribeAsync($"device/{_machine.Serial}/report");

      await _semaphore.WaitAsync();
      try
      {
        _mqttClient = newClient;
        _connectionAttempts = 0;
      }
      finally
      {
        _semaphore.Release();
      }

      Log.Info("Successfully connected to Bambu Lab printer");
    }
    catch (Exception ex)
    {
      Log.Error("Error connecting to Bambu Lab printer", ex);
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

  async Task ConnectWithBackoff()
  {
    if (_lastConnectionAttempt.HasValue && DateTime.UtcNow - _lastConnectionAttempt.Value > _backoffResetTime)
    {
      Log.Info("Resetting connection attempts after backoff period");
      _connectionAttempts = 0;
    }

    if (_connectionAttempts >= MaxConnectionAttempts)
    {
      Log.Warn($"Max connection attempts ({MaxConnectionAttempts}) reached. Waiting before retry.");
      await Task.Delay(TimeSpan.FromMinutes(2));
      _connectionAttempts = 0;
      await Connect();
      return;
    }

    var delay = Math.Min(1000 * Math.Pow(2, _connectionAttempts), 30000);
    if (_connectionAttempts > 0)
    {
      Log.Info($"Waiting {delay}ms before connection attempt {_connectionAttempts + 1}");
      await Task.Delay(TimeSpan.FromMilliseconds(delay));
    }

    _connectionAttempts++;
    await Connect();
  }

  Task OnDisconnected(MqttClientDisconnectedEventArgs args)
  {
    Log.Warn($"MQTT client disconnected: {args.Reason}");
    return Task.CompletedTask;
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
      };

      if (status.State != MachineState.Idle)
      {
        status.Progress = message.Print.Progress;
        status.EstimatedTimeRemaining = message.Print.RemainingTime * MinutesToSeconds;

        if (status.Progress > 0 && status.Progress < 100)
        {
          var total = (int)(status.EstimatedTimeRemaining / (1 - status.Progress / 100.0));
          status.ElapsedJobTime = Math.Max(0, total - status.EstimatedTimeRemaining);
        }
        else
        {
          status.ElapsedJobTime = 0;
        }
      }

      status.Temperatures = new()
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
      };

      _lastStatusUpdate = DateTime.UtcNow;
      StatusUpdated?.Invoke(this, new MachineStatusEventArgs(status));
    }
    catch (JsonException ex)
    {
      Log.Warn("Failed to deserialize MQTT message", ex);
    }
    catch (Exception ex)
    {
      Log.Error("Error processing MQTT message", ex);
    }
  }

  async Task SendPrintCommand(object command)
  {
    IMqttClient? client;
    await _semaphore.WaitAsync();
    try
    {
      client = _mqttClient;
    }
    finally
    {
      _semaphore.Release();
    }

    if (client == null || !client.IsConnected)
      return;

    try
    {
      await client.PublishAsync(
        new MqttApplicationMessageBuilder()
          .WithTopic($"device/{_machine!.Serial}/request")
          .WithPayload(JsonSerializer.SerializeToUtf8Bytes(new { print = command }))
          .Build()
      );
    }
    catch (Exception ex)
    {
      Log.Warn("Failed to send print command", ex);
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
        Log.Warn("Error during MQTT disconnect", ex);
      }
      finally
      {
        try
        {
          clientToDispose.Dispose();
        }
        catch (Exception ex)
        {
          Log.Warn("Error disposing MQTT client", ex);
        }
      }
    }
  }
}
