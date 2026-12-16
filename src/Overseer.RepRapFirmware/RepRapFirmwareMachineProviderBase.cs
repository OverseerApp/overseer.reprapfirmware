using Overseer.RepRapFirmware.Models;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;

namespace Overseer.RepRapFirmware;

public abstract class RepRapFirmwareMachineProviderBase<TMachine>(IPluginLogger log) : IMachineProvider
  where TMachine : RepRapFirmwareMachine, new()
{
  protected readonly IPluginLogger Log = log;

  protected IMachineStatusSink? Sink;

  readonly Lock _publishGate = new();

  Task _publication = Task.CompletedTask;

  // The last status the sink actually accepted. Suppression is keyed on this rather than on the last
  // status generated, so a publication that failed stays eligible for the next update to re-emit.
  MachineStatus? _lastPublished;

  public TMachine? Machine { get; protected set; }

  public abstract string MachineType { get; }

  public abstract ValueTask StartAsync(Machine machine, int intervalMs, IMachineStatusSink sink, CancellationToken cancellationToken = default);

  public abstract ValueTask StopAsync(CancellationToken cancellationToken = default);

  public async ValueTask PauseJobAsync(CancellationToken cancellationToken = default) => await ExecuteGCode("M25", cancellationToken);

  public async ValueTask ResumeJobAsync(CancellationToken cancellationToken = default) => await ExecuteGCode("M24", cancellationToken);

  public async ValueTask CancelJobAsync(CancellationToken cancellationToken = default)
  {
    await PauseJobAsync(cancellationToken);
    await ExecuteGCode("M0", cancellationToken);
  }

  public abstract ValueTask DisposeAsync();

  protected abstract Task ExecuteGCode(string command, CancellationToken cancellationToken);

  /// <summary>
  /// Queues a status for publication. Publications are chained so an asynchronous sink cannot commit
  /// a newer status ahead of an older one, and the chain is tracked so shutdown can drain it.
  /// </summary>
  protected void OnStatusUpdated(MachineStatus status)
  {
    var sink = Sink;
    if (sink is null)
      return;

    lock (_publishGate)
    {
      _publication = PublishAsync(sink, status, _publication);
    }
  }

  /// <summary>
  /// True when <paramref name="status"/> is identical to the last status the sink accepted. Compare
  /// against this rather than the last status generated: a publication that failed never becomes the
  /// published one, so the next update re-emits it instead of being suppressed as a duplicate.
  /// </summary>
  protected bool IsAlreadyPublished(MachineStatus status)
  {
    lock (_publishGate)
    {
      return _lastPublished?.Equals(status) ?? false;
    }
  }

  /// <summary>
  /// Awaits every publication queued so far. Call after clearing <see cref="Sink"/> so nothing can
  /// publish to a sink the host has already released.
  /// </summary>
  protected async Task DrainPublicationsAsync()
  {
    Task pending;
    lock (_publishGate)
    {
      pending = _publication;
      _publication = Task.CompletedTask;

      // A new session starts with a fresh sink, so nothing has been delivered to it yet.
      _lastPublished = null;
    }

    try
    {
      await pending;
    }
    catch (Exception ex)
    {
      Log.Error("Failed draining pending status publications", ex);
    }
  }

  async Task PublishAsync(IMachineStatusSink sink, MachineStatus status, Task previous)
  {
    try
    {
      await previous;
    }
    catch
    {
      // The previous publication already reported its own failure.
    }

    try
    {
      await sink.PublishAsync(status);

      lock (_publishGate)
      {
        _lastPublished = status;
      }
    }
    catch (Exception ex)
    {
      // A failed publish must not break polling or the receive loop. Leaving _lastPublished alone
      // keeps this status eligible so the next update re-emits it instead of being suppressed.
      Log.Error("Failed to publish machine status; it will be re-emitted", ex);
    }
  }

  protected static MachineState MapState(RRFMachineStatus? status, MachineState? fallback = null)
  {
    return status switch
    {
      RRFMachineStatus.Processing or RRFMachineStatus.Resuming => MachineState.Operational,
      RRFMachineStatus.Paused or RRFMachineStatus.Pausing => MachineState.Paused,
      _ => fallback ?? MachineState.Idle,
    };
  }

  protected virtual Dictionary<int, MachineTemperatureStatus> ReadTemperatures(Heat heat)
  {
    var heaters = heat.Heaters?.ToList() ?? [];
    return Machine
        ?.Tools.Where(m => m.ToolType == MachineToolType.Heater)
        .Select(m =>
        {
          var heater = m.Index >= 0 && m.Index < heaters.Count ? heaters[m.Index] : null;
          return new MachineTemperatureStatus
          {
            Actual = heater?.Current ?? 0,
            Target = heater?.Active ?? 0,
            HeaterIndex = m.Index,
          };
        })
        .ToDictionary(x => x.HeaterIndex) ?? [];
  }

  public static (int timeRemaining, double progress) CalculateCompletion(ObjectModel model, IEnumerable<Extruder> extruders, GCodeFileInfo? file)
  {
    if (file?.Filament?.Count > 0)
    {
      var totalFilament = file.Filament.Sum();
      var totalExtruded = extruders.Sum(x => x.RawPosition);
      var progress = totalFilament > 0 ? totalExtruded / totalFilament * 100d : 0;
      return (model.Job?.TimesLeft?.Filament ?? 0, Math.Max(0d, Math.Round(progress, 1)));
    }

    if (model.Job?.TimesLeft?.Slicer != null && model.Job.TimesLeft?.Slicer > 0 && model.Job.Duration != null)
    {
      var duration = model.Job.Duration ?? 0d;
      var slicerRemaining = (double)(model.Job.TimesLeft?.Slicer ?? 0);
      var estimatedTotal = duration + slicerRemaining;
      var progress = estimatedTotal > 0d ? duration / estimatedTotal * 100d : 0d;
      return ((int)(model.Job.TimesLeft?.Slicer ?? 0), Math.Max(0d, Math.Round(progress, 1)));
    }

    var fractionPrinted = file?.Size > 0 ? model.Job?.FilePosition / file.Size * 100f : 0;
    return (model.Job?.TimesLeft?.File ?? 0, fractionPrinted ?? 0);
  }
}
