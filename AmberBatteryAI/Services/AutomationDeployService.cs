using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AmberBatteryAI.Services;

/// <summary>HA REST and websocket calls used by <see cref="AutomationDeployer"/>.</summary>
public sealed class HaAutomationApi(HttpClient client, Uri baseUri, string token) : IHaAutomationApi
{
    public async Task<JsonNode?> GetAutomationConfigAsync(string id, CancellationToken ct)
    {
        using var response = await client.GetAsync($"api/config/automation/config/{Uri.EscapeDataString(id)}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    public async Task SaveAutomationConfigAsync(string id, JsonNode config, CancellationToken ct)
    {
        using var content = new StringContent(config.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync($"api/config/automation/config/{Uri.EscapeDataString(id)}", content, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task ReloadAutomationsAsync(CancellationToken ct)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("api/services/automation/reload", content, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyDictionary<string, string?>> GetAutomationAliasesAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, string?>();
        var states = JsonNode.Parse(await client.GetStringAsync("api/states", ct)) as JsonArray;
        foreach (var s in states ?? [])
        {
            if (s?["entity_id"]?.GetValue<string>() is not { } entity || !entity.StartsWith("automation.", StringComparison.Ordinal)) continue;
            var alias = s["attributes"]?["friendly_name"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(alias)) map[alias] = s["attributes"]?["id"]?.ToString();
        }
        return map;
    }

    public async Task<bool> EntityExistsAsync(string entityId, CancellationToken ct)
    {
        using var response = await client.GetAsync($"api/states/{Uri.EscapeDataString(entityId)}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    // Helpers can only be created through the websocket API ("<domain>/create").
    public async Task CreateHelperAsync(AutomationDeployer.HelperSpec helper, CancellationToken ct)
    {
        var wsUri = new UriBuilder(new Uri(baseUri, "websocket")) { Scheme = baseUri.Scheme == "https" ? "wss" : "ws" }.Uri;
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(wsUri, ct);
        await ReceiveAsync(ws, ct); // auth_required
        await SendAsync(ws, new JsonObject { ["type"] = "auth", ["access_token"] = token }, ct);
        if (await ReceiveAsync(ws, ct) is not { } auth || auth["type"]?.GetValue<string>() != "auth_ok")
            throw new InvalidOperationException("websocket authentication failed");

        var request = (JsonObject)helper.Settings.DeepClone();
        request["id"] = 1;
        request["type"] = helper.Domain + "/create";
        await SendAsync(ws, request, ct);
        var result = await ReceiveAsync(ws, ct);
        if (result?["success"]?.GetValue<bool>() != true)
            throw new InvalidOperationException($"creating {helper.EntityId} failed: {result?["error"]?["message"]}");
    }

    static Task SendAsync(ClientWebSocket ws, JsonNode message, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, ct);

    static async Task<JsonNode?> ReceiveAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult r;
        do
        {
            r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) throw new InvalidOperationException("websocket closed");
            ms.Write(buffer, 0, r.Count);
        } while (!r.EndOfMessage);
        return JsonNode.Parse(ms.ToArray());
    }
}

/// <summary>
/// With Automations:Deploy on, pushes the bundled automations to Home Assistant once at start (waiting for HA to
/// answer first). Errors are logged and never reach the optimizer.
/// </summary>
public class AutomationDeployService(
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    ILogger<AutomationDeployService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("Automations:Deploy", false)) return;
        try
        {
            await Task.Yield();
            await DeployAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError(ex, "Automation deploy failed; the optimizer is not affected.");
        }
    }

    private async Task DeployAsync(CancellationToken ct)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Automations");
        var files = Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.yaml").OrderBy(f => f, StringComparer.Ordinal).Select(f => (Path.GetFileName(f), File.ReadAllText(f))).ToList()
            : [];
        if (files.Count == 0)
        {
            logger.LogWarning("Automation deploy: no bundled automations found in {Dir}.", dir);
            return;
        }

        var overrides = AutomationDeployer.ParseOverrides(config["Automations:EntityOverrides"], out var invalid);
        if (invalid.Count > 0)
            logger.LogWarning("Automation deploy: ignoring automation_entity_overrides entries that are not old.entity=new.entity: {Entries}", string.Join("; ", invalid));
        var map = AutomationDeployer.BuildEntityMap(config, overrides);
        if (map.Count > 0)
            logger.LogInformation("Automation deploy: entity replacements: {Map}", string.Join(", ", map.Select(kv => $"{kv.Key} -> {kv.Value}")));

        var baseUrl = config["HomeAssistant:BaseUrl"] ?? "http://supervisor/core";
        if (!baseUrl.EndsWith('/')) baseUrl += "/";
        var token = config["HomeAssistant:Token"] ?? throw new InvalidOperationException("HomeAssistant:Token is missing.");
        var client = httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(baseUrl);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.Timeout = TimeSpan.FromSeconds(30);
        var api = new HaAutomationApi(client, client.BaseAddress, token);

        // HA may still be starting when the add-on is; wait up to about 10 minutes for the API.
        for (var attempt = 1; ; attempt++)
        {
            try { using var r = await client.GetAsync("api/", ct); r.EnsureSuccessStatusCode(); break; }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < 20)
            {
                logger.LogInformation("Automation deploy: Home Assistant is not ready yet ({Message}); retrying.", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
        }

        var statePath = Path.Combine(Directory.Exists("/data") ? "/data/amber-battery-ai" : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AmberBatteryAI"), "automation-deploy-state.json");
        var state = new Dictionary<string, string>();
        try
        {
            if (File.Exists(statePath)) state = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(statePath)) ?? [];
        }
        catch (Exception ex) { logger.LogWarning(ex, "Automation deploy: could not read {Path}; starting with no history.", statePath); }

        await AutomationDeployer.RunAsync(api, files, map, state, logger, ct);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
            File.WriteAllText(statePath, JsonSerializer.Serialize(state));
        }
        catch (Exception ex) { logger.LogWarning(ex, "Automation deploy: could not save {Path}.", statePath); }
    }
}
