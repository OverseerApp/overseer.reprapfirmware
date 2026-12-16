using System.Net;
using System.Net.Http.Json;
using Overseer.RepRapFirmware.Models;
using Overseer.Server.Integration.Common;
using Overseer.Server.Integration.Machines;

namespace Overseer.RepRapFirmware;

public class DuetSoftwareFrameworkMachineConfigurationProvider(Func<HttpClient> httpClientFactory) : IMachineConfigurationProvider
{
  public string MachineType => "RepRapFirmware (SBC)";

  public async Task<Machine> ConfigureAsync(Machine machine, CancellationToken cancellationToken = default)
  {
    var updatedMachine = new DuetSoftwareFrameworkMachine(machine);

    if (!RepRapFirmwareMachineConfigurationProvider.TryNormalizeBaseUrl(updatedMachine.Url, out var baseUrl))
      throw new OverseerException("invalid_request");

    updatedMachine.Url = baseUrl;

    using var httpClient = httpClientFactory();
    string? sessionKey;
    try
    {
      sessionKey = await GetSessionKey(httpClient, updatedMachine, cancellationToken);
    }
    catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
    {
      throw new OverseerException("invalid_password");
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch (Exception ex)
    {
      throw new OverseerException("machine_connect_failure", ex.Message);
    }

    if (sessionKey != null)
    {
      httpClient.DefaultRequestHeaders.Remove("X-Session-Key");
      httpClient.DefaultRequestHeaders.Add("X-Session-Key", sessionKey);
    }

    var parsedBase = new Uri(baseUrl, UriKind.Absolute);
    var wsScheme = parsedBase.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs;
    var basePath = parsedBase.AbsolutePath.TrimEnd('/');
    updatedMachine.WebSocketUri = new UriBuilder(parsedBase)
    {
      Scheme = wsScheme,
      Path = basePath + "/machine",
    }.Uri.ToString();

    ObjectModel? model;
    try
    {
      model = await httpClient.GetFromJsonAsync<ObjectModel>(
        new Uri(parsedBase, "machine/model"),
        cancellationToken
      );
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch (Exception ex)
    {
      throw new OverseerException("machine_connect_failure", ex.Message);
    }

    var tools = model?.Tools;
    var heat = model?.Heat;

    if (tools == null || heat == null)
      throw new OverseerException("machine_connect_failure");

    var machineTools = new List<MachineTool>();
    machineTools.AddRange(heat.BedHeaters.Where(i => i >= 0).Select(i => new MachineTool(MachineToolType.Heater, i, "bed")));
    machineTools.AddRange(heat.ChamberHeaters.Where(i => i >= 0).Select(i => new MachineTool(MachineToolType.Heater, i, "chamber")));

    foreach (var tool in tools)
    {
      machineTools.AddRange(tool.Heaters.Select(i => new MachineTool(MachineToolType.Heater, i)));
      machineTools.AddRange(tool.Extruders.Select(i => new MachineTool(MachineToolType.Extruder, i)));
    }

    updatedMachine.Tools = machineTools;

    return updatedMachine;
  }

  internal static async Task<string?> GetSessionKey(HttpClient client, DuetSoftwareFrameworkMachine machine, CancellationToken cancellationToken)
  {
    var password = string.IsNullOrWhiteSpace(machine.Password) ? DuetSoftwareFrameworkMachine.DefaultPassword : machine.Password;
    var baseUri = new Uri(machine.Url!.TrimEnd('/') + "/", UriKind.Absolute);
    var connectUri = new Uri(baseUri, $"machine/connect?password={Uri.EscapeDataString(password)}");
    var connection = await client.GetFromJsonAsync<MachineConnectResponse>(connectUri, cancellationToken);

    return connection?.SessionKey;
  }
}
