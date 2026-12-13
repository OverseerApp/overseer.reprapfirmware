using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;

namespace Overseer.RepRapFirmware;

/// <summary>
/// Entry point for the RepRapFirmware plugin. Overseer creates one instance per plugin load and
/// asks it for providers; there is no dependency injection container to register into.
///
/// The plugin serves two machine types: "RepRapFirmware (Standalone)" for Duet web server 2/3
/// instances and "RepRapFirmware (SBC)" for Duet Software Framework deployments.
/// </summary>
public sealed class RepRapFirmwarePlugin : IOverseerPlugin
{
  public const string StandaloneType = "RepRapFirmware (Standalone)";
  public const string SbcType = "RepRapFirmware (SBC)";

  IPluginContext _context = null!;

  public PluginDescriptor Initialize(IPluginContext context)
  {
    _context = context;
    return new PluginDescriptor(
      "overseer.reprapfirmware",
      "RepRapFirmware",
      typeof(RepRapFirmwarePlugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
      PluginCapabilities.MachineProvider
    );
  }

  public ValueTask StartAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

  public ValueTask StopAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

  public IReadOnlyList<MachineTypeDescriptor> GetMachineTypes() => MachineTypeDescriptorBuilder.FromAssembly(GetType().Assembly);

  public IMachineProvider? CreateProvider(string machineType) =>
    machineType switch
    {
      StandaloneType => new RepRapFirmwareMachineProvider(() => _context.CreateHttpClient(), _context.Logs),
      SbcType => new DuetSoftwareFrameworkMachineProvider(() => _context.CreateHttpClient(), _context.Logs),
      _ => null,
    };

  public IMachineConfigurationProvider? CreateConfigurationProvider(string machineType) =>
    machineType switch
    {
      StandaloneType => new RepRapFirmwareMachineConfigurationProvider(() => _context.CreateHttpClient()),
      SbcType => new DuetSoftwareFrameworkMachineConfigurationProvider(() => _context.CreateHttpClient()),
      _ => null,
    };

  public async ValueTask DisposeAsync() => await ValueTask.CompletedTask;
}
