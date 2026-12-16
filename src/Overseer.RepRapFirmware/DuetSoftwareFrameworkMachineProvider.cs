using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Overseer.RepRapFirmware.Models;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;

namespace Overseer.RepRapFirmware;

public class DuetSoftwareFrameworkMachineProvider(Func<HttpClient> httpClientFactory, IPluginLogger log)
  : RepRapFirmwareMachineProviderBase<DuetSoftwareFrameworkMachine>(log)
{
  private ClientWebSocket? _webSocket;
  private CancellationTokenSource? _cancellationTokenSource;
  private Task _connectionTask = Task.CompletedTask;
  private MachineStatus? _lastStatus;
  private readonly Lock _statusLock = new();

  private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

  public override string MachineType => "RepRapFirmware (SBC)";

  public override async ValueTask StartAsync(Machine machine, int intervalMs, IMachineStatusSink sink, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(machine);
    ArgumentNullException.ThrowIfNull(sink);
    // Drain the previous loop before Machine, Sink and the socket are replaced. Otherwise the old
    // receive loop can publish to the new sink or touch the replacement socket.
    await StopAsync(cancellationToken);
    cancellationToken.ThrowIfCancellationRequested();

    Machine = machine as DuetSoftwareFrameworkMachine ?? new DuetSoftwareFrameworkMachine(machine);
    Sink = sink;

    _cancellationTokenSource?.Cancel();
    _cancellationTokenSource?.Dispose();
    _cancellationTokenSource = new CancellationTokenSource();
    _connectionTask = ConnectWebSocket(_cancellationTokenSource.Token);
  }

  public override async ValueTask StopAsync(CancellationToken cancellationToken = default)
  {
    _cancellationTokenSource?.Cancel();
    _webSocket?.Dispose();
    _webSocket = null;
    Sink = null;

    // Await the receive loop before releasing its cancellation source so no publication can outlive
    // shutdown, then drain anything it queued.
    try
    {
      await _connectionTask;
    }
    catch (OperationCanceledException)
    {
    }
    catch (Exception ex)
    {
      Log.Error("RepRapFirmware WebSocket loop did not stop cleanly", ex);
    }
    finally
    {
      _connectionTask = Task.CompletedTask;
      _cancellationTokenSource?.Dispose();
      _cancellationTokenSource = null;
    }

    await DrainPublicationsAsync();
  }

  public override async ValueTask DisposeAsync() => await StopAsync();

  protected override async Task ExecuteGCode(string command, CancellationToken cancellationToken)
  {
    if (string.IsNullOrWhiteSpace(command))
      throw new ArgumentException("Command cannot be null or empty.", nameof(command));

    if (Machine is null)
      throw new InvalidOperationException("Machine is not configured");

    cancellationToken.ThrowIfCancellationRequested();

    using var httpClient = httpClientFactory();
    var sessionKey = await DuetSoftwareFrameworkMachineConfigurationProvider.GetSessionKey(httpClient, Machine, cancellationToken);

    if (sessionKey != null)
    {
      httpClient.DefaultRequestHeaders.Remove("X-Session-Key");
      httpClient.DefaultRequestHeaders.Add("X-Session-Key", sessionKey);
    }

    var baseUri = new Uri(Machine.Url!.TrimEnd('/') + "/", UriKind.Absolute);
    var uri = new Uri(baseUri, "machine/code?async=true");
    using var content = new StringContent(command, Encoding.UTF8, "text/plain");
    using var response = await httpClient.PostAsync(uri, content, cancellationToken);
    response.EnsureSuccessStatusCode();
  }

  private async Task ConnectWebSocket(CancellationToken cancellationToken)
  {
    if (Machine is null)
      throw new InvalidOperationException("Machine is not configured");

    while (!cancellationToken.IsCancellationRequested)
    {
      try
      {
        _webSocket?.Dispose();
        _webSocket = new ClientWebSocket();

        using var httpClient = httpClientFactory();
        var sessionKey = await DuetSoftwareFrameworkMachineConfigurationProvider.GetSessionKey(httpClient, Machine, cancellationToken);
        if (sessionKey == null)
        {
          OnStatusUpdated(new MachineStatus { MachineId = Machine.Id });
          await Task.Delay(5000, cancellationToken);
          continue;
        }

        var wsUri = new UriBuilder(Machine.WebSocketUri!) { Query = $"sessionKey={Uri.EscapeDataString(sessionKey)}" }.Uri;
        await _webSocket.ConnectAsync(wsUri, httpClient, cancellationToken);

        await ReceiveMessages(cancellationToken);

        if (!cancellationToken.IsCancellationRequested)
          OnStatusUpdated(new MachineStatus { MachineId = Machine.Id });
      }
      catch (Exception) when (!cancellationToken.IsCancellationRequested)
      {
        OnStatusUpdated(new MachineStatus { MachineId = Machine.Id });
        await Task.Delay(5000, cancellationToken);
      }
    }
  }

  private async Task ReceiveMessages(CancellationToken cancellationToken)
  {
    var webSocket = _webSocket;
    while (webSocket?.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
    {
      var buffer = new byte[4096];
      using var ms = new MemoryStream();
      WebSocketReceiveResult receiveResult;
      do
      {
        receiveResult = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
        if (receiveResult.MessageType == WebSocketMessageType.Close)
          return;

        ms.Write(buffer, 0, receiveResult.Count);
      } while (!receiveResult.EndOfMessage);

      var messageText = Encoding.UTF8.GetString(ms.ToArray());
      await HandleIncomingMessage(messageText, cancellationToken);
    }
  }

  async Task HandleIncomingMessage(string messageText, CancellationToken cancellationToken)
  {
    try
    {
      await AcknowledgeMessage(cancellationToken);

      if (string.IsNullOrWhiteSpace(messageText))
        return;

      if (Machine is null)
        return;

      var model = JsonSerializer.Deserialize<ObjectModel>(messageText, _jsonOptions);

      if (model == null)
        return;

      var nextStatus = new MachineStatus { MachineId = Machine.Id, State = MapState(model.State?.Status, _lastStatus?.State) };

      var temperatures = model.Heat != null ? ReadTemperatures(model.Heat) : _lastStatus?.Temperatures ?? [];
      nextStatus = nextStatus with { Temperatures = temperatures };

      var elapsedJobTime = model.Job?.Duration ?? _lastStatus?.ElapsedJobTime ?? 0;

      if (nextStatus.State == MachineState.Operational || nextStatus.State == MachineState.Paused)
      {
        var file = model.Job?.File;

        if (file != null)
        {
          var extruders = model.Move?.Extruders ?? new List<Extruder>();
          var (timeRemaining, progress) = CalculateCompletion(model, extruders, file);
          nextStatus = nextStatus with
          {
            ElapsedJobTime = elapsedJobTime,
            Progress = progress,
            EstimatedTimeRemaining = timeRemaining,
          };
        }
        else
        {
          nextStatus = nextStatus with
          {
            ElapsedJobTime = elapsedJobTime,
            Progress = _lastStatus?.Progress ?? 0,
            EstimatedTimeRemaining = _lastStatus?.EstimatedTimeRemaining ?? 0,
          };
        }
      }

      if (IsAlreadyPublished(nextStatus))
        return;

      lock (_statusLock)
      {
        _lastStatus = nextStatus;
      }

      OnStatusUpdated(nextStatus);
    }
    catch (Exception ex)
    {
      Log.Error("Error handling incoming message", ex);
    }
  }

  async Task AcknowledgeMessage(CancellationToken cancellationToken)
  {
    var webSocket = _webSocket;
    if (webSocket == null || webSocket.State != WebSocketState.Open)
      return;

    var message = new ArraySegment<byte>(Encoding.UTF8.GetBytes("OK\n"));
    await webSocket.SendAsync(message, WebSocketMessageType.Text, true, cancellationToken);
  }

  protected override Dictionary<int, MachineTemperatureStatus> ReadTemperatures(Heat heat)
  {
    var heaters = heat.Heaters?.ToList() ?? [];
    return Machine
        ?.Tools.Where(m => m.ToolType == MachineToolType.Heater)
        .Select(m =>
        {
          var heater = m.Index >= 0 && m.Index < heaters.Count ? heaters[m.Index] : null;
          var previous = _lastStatus?.Temperatures?.GetValueOrDefault(m.Index);

          // Actual and target are carried forward independently. Returning the previous status wholesale
          // when the reading is missing discarded a new target, so { current: null, active: 0 } kept
          // showing the old setpoint instead of reporting that the heater was switched off.
          return new MachineTemperatureStatus
          {
            Actual = heater?.Current ?? previous?.Actual ?? 0,
            Target = heater?.Active ?? previous?.Target ?? 0,
            HeaterIndex = m.Index,
          };
        })
        .ToDictionary(x => x.HeaterIndex) ?? [];
  }
}
