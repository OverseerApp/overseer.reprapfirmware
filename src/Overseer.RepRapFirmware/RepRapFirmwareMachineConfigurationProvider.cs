using System.Text.Json;
using Overseer.RepRapFirmware.Models;
using Overseer.Server.Integration.Common;
using Overseer.Server.Integration.Machines;

namespace Overseer.RepRapFirmware;

public class RepRapFirmwareMachineConfigurationProvider(Func<HttpClient> httpClientFactory) : IMachineConfigurationProvider
{
  public string MachineType => "RepRapFirmware (Standalone)";

  public async Task<Machine> ConfigureAsync(Machine machine, CancellationToken cancellationToken = default)
  {
    var updatedMachine = new RepRapFirmwareMachine(machine);

    if (!TryNormalizeBaseUrl(updatedMachine.Url, out var baseUrl))
      throw new OverseerException("invalid_request");

    updatedMachine.Url = baseUrl;

    using var httpClient = httpClientFactory();
    var password = string.IsNullOrWhiteSpace(updatedMachine.Password) ? RepRapFirmwareMachine.DefaultPassword : updatedMachine.Password;

    ConnectResponse? connectResponse;
    try
    {
      var connectUri = $"{baseUrl.TrimEnd('/')}/rr_connect?password={Uri.EscapeDataString(password)}&sessionKey=yes";
      var connectResponseStr = await httpClient.GetStringAsync(connectUri, cancellationToken);
      connectResponse = JsonSerializer.Deserialize<ConnectResponse>(
        connectResponseStr,
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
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

    if (connectResponse == null)
      throw new OverseerException("machine_connect_failure");

    if (connectResponse.Err == 1)
      throw new OverseerException("invalid_password");

    if (connectResponse.Err != 0)
      throw new OverseerException("machine_connect_failure", $"rr_connect returned error code {connectResponse.Err}.");

    var tools = await FetchModel<IEnumerable<Tool>>(
      httpClient,
      baseUrl,
      connectResponse.SessionKey,
      "tools",
      string.Empty,
      cancellationToken
    );
    var heat = await FetchModel<Heat>(
      httpClient,
      baseUrl,
      connectResponse.SessionKey,
      "heat",
      string.Empty,
      cancellationToken
    );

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

  internal static bool TryNormalizeBaseUrl(string? input, out string normalized)
  {
    normalized = string.Empty;
    if (string.IsNullOrWhiteSpace(input))
      return false;

    var candidate = input.Trim();
    if (!candidate.Contains(Uri.SchemeDelimiter))
      candidate = Uri.UriSchemeHttp + Uri.SchemeDelimiter + candidate;

    if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
      return false;

    if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
      return false;

    // Endpoints are appended by string concatenation, so the query and fragment must be dropped: for
    // "http://printer/#/dashboard" a trailing slash lands after the fragment, and rr_connect plus the
    // password would be appended into the fragment, sending the request to "/" unauthenticated.
    var builder = new UriBuilder(uri)
    {
      Query = string.Empty,
      Fragment = string.Empty,
    };

    var path = builder.Uri.AbsolutePath;
    builder.Path = path.EndsWith("/", StringComparison.Ordinal) ? path : path.TrimEnd('/') + "/";

    normalized = builder.Uri.ToString();
    return true;
  }

  static async Task<T?> FetchModel<T>(
    HttpClient httpClient,
    string url,
    long sessionKey,
    string? key = null,
    string flags = "d99fno",
    CancellationToken cancellationToken = default
  )
  {
    var query = new Dictionary<string, string> { { "flags", flags } };
    if (!string.IsNullOrWhiteSpace(key))
      query.Add("key", key);

    var uriBuilder = new UriBuilder(new Uri(new Uri(url, UriKind.Absolute), "rr_model"));
    if (query.Count > 0)
    {
      var queryString = string.Join("&", query.Select(kvp => $"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value)}"));
      uriBuilder.Query = queryString;
    }

    using var request = new HttpRequestMessage(HttpMethod.Get, uriBuilder.Uri);
    request.Headers.Add("X-Session-Key", sessionKey.ToString());

    using var response = await httpClient.SendAsync(request, cancellationToken);
    response.EnsureSuccessStatusCode();

    var content = await response.Content.ReadAsStringAsync(cancellationToken);
    if (string.IsNullOrWhiteSpace(content))
      return default;

    var modelResponse = JsonSerializer.Deserialize<ModelResponse<T>>(content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    return modelResponse != null ? modelResponse.Result : default;
  }
}
