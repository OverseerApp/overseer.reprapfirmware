using System.Diagnostics;
using System.Text.Json;
using Overseer.RepRapFirmware.Models;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;

namespace Overseer.RepRapFirmware;

public class RepRapFirmwareMachineProvider(Func<HttpClient> httpClientFactory, IPluginLogger log)
  : RepRapFirmwareMachineProviderBase<RepRapFirmwareMachine>(log)
{
  static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

  System.Timers.Timer? _timer;
  CancellationTokenSource? _cancellation;
  int _exceptionCount;
  readonly Stopwatch _stopwatch = new();
  readonly SemaphoreSlim _pollLock = new(1, 1);
  ConnectResponse? _cachedSession;
  bool _disposed;

  const int MaxExceptionCount = 5;
  const int ExceptionBackoffMinutes = 2;

  // Bounds a single status cycle so a stalled request cannot hold the poll lock open indefinitely.
  static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

  public override string MachineType => "RepRapFirmware (Standalone)";

  public override async ValueTask StartAsync(
    Machine machine,
    int intervalMs,
    IMachineStatusSink sink,
    CancellationToken cancellationToken = default
  )
  {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(machine);
    ArgumentNullException.ThrowIfNull(sink);

    // Stop first so a cancelled start cannot leave a timer or poll running behind.
    await StopAsync(cancellationToken);
    cancellationToken.ThrowIfCancellationRequested();

    Machine = machine as RepRapFirmwareMachine ?? new RepRapFirmwareMachine(machine);
    Sink = sink;

    _cachedSession = null;
    _cancellation = new CancellationTokenSource();

    _timer?.Dispose();
    _timer = new(intervalMs) { AutoReset = false };
    _timer.Elapsed += async (sender, args) =>
    {
      try
      {
        await Poll();
      }
      catch (Exception ex)
      {
        Log.Error("Unhandled exception in poll timer callback", ex);
      }
      finally
      {
        try
        {
          _timer?.Start();
        }
        catch (ObjectDisposedException)
        {
          /* timer was disposed during poll */
        }
      }
    };
    _timer.Start();
  }

  public override async ValueTask StopAsync(CancellationToken cancellationToken = default)
  {
    _timer?.Dispose();
    _timer = null;
    _cancellation?.Cancel();
    _cachedSession = null;
    Sink = null;

    // Let the in-flight poll abandon and finish before its resources go away, then drain anything it
    // queued for the sink.
    try
    {
      await _pollLock.WaitAsync(CancellationToken.None);
    }
    catch (ObjectDisposedException)
    {
      return;
    }

    try
    {
      _cancellation?.Dispose();
      _cancellation = null;
    }
    finally
    {
      _pollLock.Release();
    }

    await DrainPublicationsAsync();
  }

  public override async ValueTask DisposeAsync()
  {
    if (_disposed)
      return;

    await StopAsync();
    _disposed = true;
    _pollLock.Dispose();
  }

  async Task Poll()
  {
    if (Machine is null)
      return;

    if (_disposed)
      return;

    if (!await _pollLock.WaitAsync(0))
      return;

    try
    {
      // During backoff, emit an offline status but still attempt to acquire
      // (matches original behavior — allows immediate recovery when the machine comes back)
      if (_stopwatch.IsRunning && _stopwatch.Elapsed.TotalMinutes < ExceptionBackoffMinutes)
      {
        OnStatusUpdated(new MachineStatus { MachineId = Machine.Id });
      }

      // The session source is created once per StartAsync and only ever cancelled by StopAsync, so a
      // shutdown that lands while this cycle is starting can still reach these requests. Replacing it
      // here let a stop cancel a source this poll was about to discard, leaving the replacement request
      // running uncancellable.
      var session = _cancellation;
      if (session is null || session.IsCancellationRequested)
        return;

      try
      {
        // The linked child only bounds this cycle's own requests.
        using var cycle = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        cycle.CancelAfter(RequestTimeout);

        var status = await AcquireStatus(cycle.Token);
        _exceptionCount = 0;
        _stopwatch.Stop();

        OnStatusUpdated(status);
      }
      catch (OperationCanceledException) when (session.IsCancellationRequested)
      {
        // Shutdown cancelled this cycle; nothing to report.
      }
      catch (OperationCanceledException)
      {
        // The per-cycle deadline expired; count it like any other failure so backoff applies.
        Log.Warn("Timed out acquiring machine status");
        _cachedSession = null;

        if (++_exceptionCount >= MaxExceptionCount)
        {
          _stopwatch.Restart();
          Log.Error("Max consecutive failure count reached, throttling updates");
        }
        OnStatusUpdated(new MachineStatus { MachineId = Machine.Id });
      }
      catch (Exception ex)
      {
        Log.Error("Exception while polling machine status", ex);
        _cachedSession = null;

        if (++_exceptionCount >= MaxExceptionCount)
        {
          _stopwatch.Restart();
          Log.Error("Max consecutive failure count reached, throttling updates", ex);
        }
        OnStatusUpdated(new MachineStatus { MachineId = Machine.Id });
      }
    }
    finally
    {
      _pollLock.Release();
    }
  }

  async Task<MachineStatus> AcquireStatus(CancellationToken cancellation)
  {
    if (Machine is null)
      throw new InvalidOperationException("Machine is not configured");

    var status = new MachineStatus { MachineId = Machine.Id };
    var model = await FetchModel<ObjectModel>(cancellation: cancellation);

    if (model == null)
      return status;

    var state = MapState(model.State?.Status);
    var temperatures = model.Heat != null ? ReadTemperatures(model.Heat) : status.Temperatures;
    status = status with { State = state, Temperatures = temperatures };

    if (status.State == MachineState.Operational || status.State == MachineState.Paused)
    {
      var extruders = await FetchModel<List<Extruder>>("move.extruders", string.Empty, cancellation);
      var file = await FetchModel<GCodeFileInfo>("job.file", string.Empty, cancellation);

      if (extruders != null)
      {
        var (timeRemaining, progress) = CalculateCompletion(model, extruders, file);
        status = status with
        {
          ElapsedJobTime = model.Job?.Duration ?? 0,
          Progress = progress,
          EstimatedTimeRemaining = timeRemaining,
        };
      }
      else
      {
        status = status with { ElapsedJobTime = model.Job?.Duration ?? 0 };
      }
    }

    return status;
  }

  protected override async Task ExecuteGCode(string command, CancellationToken cancellationToken)
  {
    using var response = await SendRequest(
      "rr_gcode",
      new Dictionary<string, string> { { "gcode", command } },
      cancellation: cancellationToken
    );
    response.EnsureSuccessStatusCode();
  }

  async Task<T?> FetchModel<T>(string? key = null, string flags = "d99fno", CancellationToken cancellation = default)
  {
    var query = new Dictionary<string, string> { { "flags", flags } };
    if (!string.IsNullOrWhiteSpace(key))
    {
      query.Add("key", key);
    }

    var response = await SendRequest<ModelResponse<T>>("rr_model", query, cancellation);
    return response != null ? response.Result : default;
  }

  async Task<T?> SendRequest<T>(string resource, Dictionary<string, string>? query = null, CancellationToken cancellation = default)
  {
    using var response = await SendRequest(resource, query, cancellation);
    var content = await response.Content.ReadAsStringAsync(cancellation);
    if (string.IsNullOrWhiteSpace(content))
      return default;

    return JsonSerializer.Deserialize<T>(content, JsonOptions);
  }

  async Task<HttpResponseMessage> SendRequest(
    string resource,
    Dictionary<string, string>? query = null,
    CancellationToken cancellation = default,
    bool isRetry = false
  )
  {
    if (Machine is null)
      throw new InvalidOperationException("Machine is not configured");

    var password = string.IsNullOrWhiteSpace(Machine.Password) ? RepRapFirmwareMachine.DefaultPassword : Machine.Password;
    var session = await GetOrCreateSession(password, cancellation);

    var baseUrl = Machine.Url!.TrimEnd('/');
    var uriBuilder = new UriBuilder($"{baseUrl}/{resource}");
    if (query != null && query.Count > 0)
    {
      var queryString = string.Join("&", query.Select(kvp => $"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value)}"));
      uriBuilder.Query = queryString;
    }

    using var request = new HttpRequestMessage(HttpMethod.Get, uriBuilder.Uri);
    request.Headers.Add("X-Session-Key", session.SessionKey.ToString());

    using var httpClient = httpClientFactory();
    var response = await httpClient.SendAsync(request, cancellation);

    // If the request failed and we haven't retried yet, invalidate the
    // cached session and try once more with a fresh connection.
    if (!response.IsSuccessStatusCode && !isRetry)
    {
      response.Dispose();
      _cachedSession = null;
      return await SendRequest(resource, query, cancellation, isRetry: true);
    }

    response.EnsureSuccessStatusCode();
    return response;
  }

  async Task<ConnectResponse> GetOrCreateSession(string password, CancellationToken cancellation)
  {
    if (_cachedSession != null)
      return _cachedSession;

    _cachedSession = await FetchConnect(password, cancellation);
    return _cachedSession;
  }

  async Task<ConnectResponse> FetchConnect(string password, CancellationToken cancellation)
  {
    if (Machine is null)
      throw new InvalidOperationException("Machine is not configured");

    // Password must be in the query string per the RRF HTTP API specification
    var connectUri = $"{Machine.Url!.TrimEnd('/')}/rr_connect?password={Uri.EscapeDataString(password)}&sessionKey=yes";
    using var httpClient = httpClientFactory();
    var connectResponseStr = await httpClient.GetStringAsync(connectUri, cancellation);
    var connectResponse = JsonSerializer.Deserialize<ConnectResponse>(connectResponseStr, JsonOptions);

    if (connectResponse == null)
      throw new InvalidOperationException("Failed to deserialize connect response");

    if (connectResponse.Err != 0)
      throw new InvalidOperationException($"rr_connect failed with error code {connectResponse.Err}");

    return connectResponse;
  }
}
